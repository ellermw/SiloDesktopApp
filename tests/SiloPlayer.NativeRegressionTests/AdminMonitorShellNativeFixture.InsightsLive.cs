using System.Globalization;
using System.Text.Json.Nodes;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Admin;
using SiloPlayer.Helpers;
using SiloPlayer.Views.Admin;
using Windows.Foundation;

/// <summary>
/// Insights › Live (official 8050e7785, #7062) over synthetic reads: a server without TV administration, the wait for its answer and for the
/// first figures, the totals, the four lists and the sessions, "Show more", a Refresh, failed and empty reads, at 1440 and 560 wide. No live
/// server, account or user data.
/// </summary>
internal static partial class AdminMonitorShellNativeFixture
{
    private static async Task InsightsLiveAsync(Window window, Server server, AuthService auth, NavigationService navigation)
    {
        var data = server.Insights;
        server.SessionCount = 3;
        server.RestartRequired = false;
        var frame = new Frame { Background = (Brush)Application.Current.Resources["AppBackgroundBrush"] };
        window.Content = frame;
        navigation.Frame = frame;
        AdminRouteRequest Request(params (string, string)[] query) =>
            new(AdminRoute.Insights, query.Length == 0 ? null : query.ToDictionary(pair => pair.Item1, pair => pair.Item2, StringComparer.Ordinal));

        AdminShellPage shell = null!;
        Frame inner = null!;
        AdminInsightsPage insights = null!;
        // A new sign-in: what the server said about TV administration is asked again.
        async Task SignIn(AdminRouteRequest request)
        {
            if (frame.Content is AdminShellPage previous)
            {
                frame.Navigate(typeof(Page));
                await Until(() => !previous.IsLoaded);
            }
            auth.SetCurrentUser(new SiloPlayer.Core.Models.Auth.UserInfo { Id = "1", Username = "synthetic-admin", Role = "user" });
            auth.SetCurrentUser(new SiloPlayer.Core.Models.Auth.UserInfo { Id = "1", Username = "synthetic-admin", Role = "admin" });
            frame.Navigate(typeof(AdminShellPage), request);
            shell = (AdminShellPage)frame.Content;
            inner = (Frame)Field(shell, "_frame")!;
            insights = (AdminInsightsPage)inner.Content;
        }

        T? Find<T>(DependencyObject root, string id) where T : DependencyObject =>
            Descendants(root).OfType<T>().FirstOrDefault(element => AutomationProperties.GetAutomationId(element) == id);
        async Task Wait(Func<bool> condition, int milliseconds = 8000) => await Until(() => { try { return condition(); } catch (Exception) { return false; } }, milliseconds);
        static bool Shows(DependencyObject node)
        {
            for (var current = node; current != null; current = VisualTreeHelper.GetParent(current))
                if (current is UIElement { Visibility: Visibility.Collapsed }) return false;
            return true;
        }
        bool Has(DependencyObject root, string text) => Descendants(root).OfType<TextBlock>().Any(label => label.Text == text && Shows(label));
        string[] ReadsOf(string part) { lock (data.Calls) return data.Calls.Where(call => call.Contains(part, StringComparison.Ordinal)).ToArray(); }
        int Summaries() => ReadsOf("/tv/live/insights?").Length;
        int Histories() => ReadsOf("/tv/live/history?").Length;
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

        ScrollViewer Scroll() => (ScrollViewer)Field(insights, "_scroll")!;
        FrameworkElement? Part(string id) => Find<FrameworkElement>(insights, id);
        FrameworkElement? Table() => Part("AdminInsightsLiveTable");
        ScrollViewer Sideways() => Descendants(Table()!).OfType<ScrollViewer>().First();
        Grid[] Rows() => Table() is { } table
            ? Descendants(table).OfType<Grid>().Where(grid => AutomationProperties.GetAutomationId(grid) == "AdminInsightsLiveRow").ToArray() : [];
        Grid? Row(string id) => Rows().FirstOrDefault(row => (string)row.Tag == id);
        int Listed() => Table() is { } table && Descendants(table).OfType<ItemsRepeater>().FirstOrDefault()?.ItemsSourceView is { } view ? view.Count : 0;
        Button? More() => Find<Button>(insights, "AdminInsightsLiveMore");
        bool MoreShown() => More() is { } more && Shows(more);
        Border? Error() => Find<Border>(insights, "AdminInsightsSectionError") is { } error && Shows(error) ? error : null;
        Button? Retry() => Error() is { } error ? Descendants(error).OfType<Button>().FirstOrDefault(button => AutomationProperties.GetName(button) == "Retry") : null;
        Rect Bounds(FrameworkElement element) => element.TransformToVisual(insights).TransformBounds(new Rect(0, 0, element.ActualWidth, element.ActualHeight));
        string[] Cards() => ["AdminInsightsLiveCard_Channels", "AdminInsightsLiveCard_Methods", "AdminInsightsLiveCard_Reasons", "AdminInsightsLiveCard_Failures"];
        // What stands on the page before and after the figures arrive: the four tiles, the four cards and the top of the sessions card.
        Rect[] Regions() => Enumerable.Range(0, 4).Select(index => Bounds(Part("AdminInsightsLiveTile" + index)!))
            .Concat(Cards().Select(id => Bounds(Part(id)!)))
            .Append(Bounds(Part("AdminInsightsLiveSessions")!) with { Height = 0 }).ToArray();
        bool Loaded(int count) => Listed() == count && Rows().Length > 0;
        async Task ToBottom()
        {
            // The virtualized list estimates its height until the last rows are made.
            for (var pass = 0; pass < 4; pass++)
            {
                Scroll().ChangeView(null, Scroll().ScrollableHeight, null, true);
                await Task.Delay(200);
            }
        }
        async Task ToTop()
        {
            Scroll().ChangeView(null, 0, null, true);
            await Task.Delay(250);
        }
        // Rows are built only near the view: the sessions are brought into it before their rows are read.
        async Task ToSessions()
        {
            Scroll().ChangeView(null, Math.Max(0, Bounds(Part("AdminInsightsLiveSessions")!).Y + Scroll().VerticalOffset - 80), null, true);
            await Task.Delay(400);
        }

        foreach (var width in new[] { 1440, 560 })
        {
            await Resize(width);
            data.ServeCapabilities = true;
            data.LiveEmpty = data.FailLive = data.FailLiveHistory = data.FailLiveHistoryNext = false;
            data.LiveRevision = 0;

            // ── A server without TV administration ───────────
            data.HasLiveTv = false;
            var reads = Summaries();
            await SignIn(Request(("tab", "livetv")));
            await Wait(() => Descendants(insights).OfType<AdminActivityPage>().Any(page => page.IsLoaded));
            await Task.Delay(600);
            Check(Descendants(insights).OfType<AdminActivityPage>().Any() && Find<Button>(insights, "AdminInsightsTab_livetv")!.Visibility == Visibility.Collapsed &&
                Summaries() == reads && shell.CurrentRequest.Get("tab") == "livetv",
                $"{width}: without TV administration there is no Live tab, nothing of it is read and the location shows the live streams");

            // ── Waiting for the answer, then for the figures ─
            data.HasLiveTv = true;
            var answer = data.HoldTvSettings = new TaskCompletionSource();
            var first = data.HoldLive = new TaskCompletionSource();
            await SignIn(Request(("tab", "livetv")));
            await Wait(() => Part("AdminInsightsCheckingLiveTv") is { ActualHeight: > 0 });
            Check(Part("AdminInsightsCheckingLiveTv") is { ActualHeight: 256 } && Summaries() == reads,
                $"{width}: before the server has answered, the location waits on a 256px placeholder");
            data.HoldTvSettings = null;
            answer.SetResult();
            await Wait(() => Part("AdminInsightsLiveSkeleton") is { ActualHeight: > 0 } && Part("AdminInsightsLiveTile0") is { ActualHeight: > 0 });
            await Task.Delay(400);
            var before = Regions();
            await CaptureAsync(frame, $"admin-insights-live-loading-{width}.png");
            data.HoldLive = null;
            first.SetResult();
            await Wait(() => Loaded(25));
            await Task.Delay(500);
            var after = Regions();
            var moved = Enumerable.Range(0, before.Length).Where(index => Math.Abs(before[index].X - after[index].X) > 1 || Math.Abs(before[index].Y - after[index].Y) > 1 ||
                Math.Abs(before[index].Width - after[index].Width) > 1 || Math.Abs(before[index].Height - after[index].Height) > 1).ToArray();
            Check(moved.Length == 0, $"{width}: tiles, cards and the sessions card keep their places when the figures arrive " +
                string.Join(" | ", moved.Select(index => $"#{index} {before[index]} to {after[index]}")));

            // ── The tab ──────────────────────────────────────
            var tab = Find<Button>(insights, "AdminInsightsTab_livetv")!;
            Check(AutomationProperties.GetName(tab) == "Live" && tab.Visibility == Visibility.Visible &&
                Bounds(tab).X > Bounds(Find<Button>(insights, "AdminInsightsTab_ai")!).X, $"{width}: Live is the last tab");
            var strip = (ScrollViewer)Field(insights, "_tabScroll")!;
            var place = tab.TransformToVisual(strip).TransformPoint(default).X;
            Check(place >= -1 && place + tab.ActualWidth <= strip.ActualWidth + 1, $"{width}: the strip shows the selected tab ({place:0} of {strip.ActualWidth:0})");
            Check(Part("AdminInsightsFilter_allLibraries") == null && Part("AdminInsightsFilter_allAccounts") != null &&
                Part("AdminInsightsFilter_timezone") != null && Part("AdminInsightsRange_30d") != null, $"{width}: range, account and time zone filters; no library");
            var summary = ReadsOf("/tv/live/insights?").Last();
            var history = ReadsOf("/tv/live/history?").Last();
            Check(summary.Contains("/tv/live/insights?range=30d&tz=", StringComparison.Ordinal) && history.EndsWith("&limit=25", StringComparison.Ordinal) &&
                !summary.Contains("refresh", StringComparison.Ordinal), $"{width}: both reads send the window: {summary} | {history}");
            Check(Has(Part("AdminInsightsLiveTile0")!, "Live sessions") && Has(Part("AdminInsightsLiveTile0")!, "1,234") && Has(Part("AdminInsightsLiveTile1")!, "12.6h") &&
                Has(Part("AdminInsightsLiveTile2")!, "Active accounts") && Has(Part("AdminInsightsLiveTile2")!, "6") && Has(Part("AdminInsightsLiveTile3")!, "3"),
                $"{width}: four totals");
            Check(Has(Part(Cards()[0])!, "Top channels") && Has(Part(Cards()[0])!, "101 News One") && Has(Part(Cards()[0])!, "Deleted channel") &&
                Has(Part(Cards()[0])!, "2 sessions") && Has(Part(Cards()[1])!, "Direct Play") && Has(Part(Cards()[1])!, "Direct Streaming") &&
                Has(Part(Cards()[2])!, "Interlaced") && Has(Part(Cards()[2])!, "Unknown audio channel count") &&
                Has(Part(Cards()[3])!, "Source disconnected") && Has(Part(Cards()[3])!, "Source stream limit reached"),
                $"{width}: top channels, play methods, conversion reasons and failure reasons");
            await CaptureAsync(frame, $"admin-insights-live-{width}.png");
            await ToSessions();
            await Wait(() => Row("s0") != null && Row("s3") != null);
            Check(new[] { "Started", "Channel", "Viewer", "Watch time", "Play method", "Why" }.All(label => Has(Table()!, label)), $"{width}: six columns");
            Check(Has(Row("s0")!, "101 News One") && Has(Row("s0")!, "NO") && Has(Row("s0")!, "Morning Report, Midday") && Has(Row("s0")!, "Den") &&
                Has(Row("s0")!, "Silo Android") && Has(Row("s0")!, "1h 2m") && Has(Row("s0")!, "Direct Play") && !Has(Row("s0")!, "Failed"),
                $"{width}: a watched session names channel, programs, viewer, client, time and method");
            Check(Has(Row("s1")!, "Transcode") && Has(Row("s1")!, "The video is interlaced, so it is deinterlaced") && Has(Row("s1")!, "The audio is AC-3, which not every player plays"),
                $"{width}: every reason is said");
            Check(Has(Row("s2")!, "Failed") && Has(Row("s2")!, "Source stream limit reached") && Has(Row("s2")!, "No guide data") && !Has(Row("s2")!, "Direct Play") &&
                Has(Row("s3")!, "Failed") && Has(Row("s3")!, "Source disconnected") && Has(Row("s3")!, "Transcode"),
                $"{width}: a refused start and a session that played and then failed both say so");
            var cut = Rows().SelectMany(row => Descendants(row).OfType<TextBlock>()).Where(label => Shows(label) && label.IsTextTrimmed).Select(label => label.Text).ToArray();
            Check(cut.Length == 0, $"{width}: nothing in the table is cut off: {string.Join(" | ", cut.Take(4))}");
            var columns = Rows()[0].ColumnDefinitions.Select(column => column.Width.Value).ToArray();
            Check(Rows().All(row => row.ColumnDefinitions.Select(column => column.Width.Value).SequenceEqual(columns)), $"{width}: every row shares one set of columns");
            if (width >= 1024) Check(Sideways().ScrollableWidth < 1, $"{width}: the table fits its card");
            else Check(Sideways().ScrollableWidth > 1 && Bounds(Table()!).Right <= insights.ActualWidth + 0.5, $"{width}: the table scrolls sideways inside its card");
            Check(MoreShown() && AutomationProperties.GetName(More()!) == "Show more", $"{width}: a list with a next page offers Show more");
            await CaptureAsync(frame, $"admin-insights-live-sessions-{width}.png");
            if (width < 1024)
            {
                Sideways().ChangeView(Sideways().ScrollableWidth, null, null, true);
                await Task.Delay(300);
                await CaptureAsync(frame, $"admin-insights-live-sessions-{width}-right.png");
                Sideways().ChangeView(0, null, null, true);
            }

            // ── Show more ────────────────────────────────────
            await ToBottom();
            var last = Row("s24");
            Check(last != null && MoreShown(), $"{width}: the end of the first page is reached");
            More()!.Focus(FocusState.Keyboard);
            await Task.Delay(300);
            var offset = Scroll().VerticalOffset;
            var next = data.HoldLiveHistory = new TaskCompletionSource();
            reads = Histories();
            await Click(More);
            await Wait(() => More() is { IsEnabled: false });
            Check(More() is { IsEnabled: false } busy && ReferenceEquals(FocusManager.GetFocusedElement(frame.XamlRoot), busy) &&
                Math.Abs(Scroll().VerticalOffset - offset) < 2, $"{width}: while the next page is read the button takes no press, keeps the focus and the page stays put");
            data.HoldLiveHistory = null;
            next.SetResult();
            await Wait(() => Listed() == 40);
            await Task.Delay(500);
            Check(Listed() == 40 && Histories() == reads + 1 && ReadsOf("/tv/live/history?").Last().EndsWith("&limit=25&cursor=p2", StringComparison.Ordinal),
                $"{width}: Show more reads the next cursor once");
            Check(Math.Abs(Scroll().VerticalOffset - offset) < 2 && ReferenceEquals(Row("s24"), last) && !MoreShown(),
                $"{width}: the rows are added under the ones shown and the button goes on the last page ({offset:0} to {Scroll().VerticalOffset:0})");
            await ToBottom();
            Check(Row("s39") != null && Rows().Length < 40, $"{width}: only the rows near the view are built ({Rows().Length} of 40)");

            // ── Refresh ──────────────────────────────────────
            await ToTop();
            await ToSessions();
            await Wait(() => Row("s0") != null && Row("s3") != null);
            offset = Scroll().VerticalOffset;
            var unchanged = Row("s0");
            var changed = Row("s3");
            data.LiveRevision = 1;
            reads = Histories();
            var totals = Summaries();
            await Click(() => Find<Button>(insights, "AdminInsightsRefresh"));
            await Wait(() => Row("s3") is { } row && Has(row, "Silo TV"));
            await Task.Delay(700);
            Check(Summaries() == totals + 1 && Histories() == reads + 2 && Has(Part("AdminInsightsLiveTile0")!, "1,235"),
                $"{width}: Refresh reads the totals and as many pages as were on screen");
            Check(Listed() == 40 && ReferenceEquals(Row("s0"), unchanged) && !ReferenceEquals(Row("s3"), changed) && Math.Abs(Scroll().VerticalOffset - offset) < 2,
                $"{width}: only the row that changed is drawn again and the page stays put");

            // ── A new window keeps the figures while it is read ──
            var held = data.HoldLive = new TaskCompletionSource();
            await Click(() => Find<Button>(insights, "AdminInsightsRange_7d"));
            await Wait(() => ReadsOf("/tv/live/insights?").Last().Contains("range=7d", StringComparison.Ordinal));
            await Task.Delay(300);
            Check(Listed() == 40 && Has(Part("AdminInsightsLiveTile0")!, "1,235") && Part("AdminInsightsLiveSkeleton")!.Visibility == Visibility.Collapsed,
                $"{width}: another range keeps the figures and rows on screen until its own arrive");
            data.HoldLive = null;
            held.SetResult();
            await Wait(() => Listed() == 25);

            // ── A failed next page ───────────────────────────
            await Open(Request(("tab", "livetv")));
            await Wait(() => Loaded(25));
            data.FailLiveHistoryNext = true;
            await ToBottom();
            await Click(More);
            await Wait(() => Error() != null);
            await ToBottom();
            Check(Error() != null && Listed() == 25 && !MoreShown(), $"{width}: a failed next page keeps the rows and offers Retry under them");
            data.FailLiveHistoryNext = false;
            reads = Histories();
            await Click(Retry);
            await Wait(() => Listed() == 40);
            Check(Listed() == 40 && Error() == null && Histories() == reads + 1 && ReadsOf("/tv/live/history?").Last().EndsWith("&cursor=p2", StringComparison.Ordinal),
                $"{width}: Retry reads that page again");

            // ── A session list that cannot be read ───────────
            data.FailLiveHistory = true;
            await Open(Request(("tab", "livetv")));
            await Wait(() => Error() != null);
            await Task.Delay(300);
            var sessions = Part("AdminInsightsLiveSessions")!;
            Check(Has(Part("AdminInsightsLiveTile0")!, "1,235") && Listed() == 0 && !MoreShown() && !Has(sessions, "No Live sessions in this period.") &&
                Descendants(sessions).OfType<Border>().Any(border => AutomationProperties.GetAutomationId(border) == "AdminInsightsSectionError"),
                $"{width}: the totals stand and the sessions card says it failed, not that there were none");
            await ToSessions();
            await CaptureAsync(frame, $"admin-insights-live-history-failed-{width}.png");
            data.FailLiveHistory = false;
            totals = Summaries();
            await Click(Retry);
            await Wait(() => Loaded(25));
            Check(Error() == null && Listed() == 25 && Summaries() == totals, $"{width}: its Retry reads the sessions alone");

            // ── Location filters ─────────────────────────────
            await Open(Request(("tab", "livetv"), ("tz", "Asia/Tokyo"), ("library_id", "4"), ("user_id", "7"), ("range", "custom"),
                ("from", "2026-12-01"), ("to", "2026-12-15")));
            await Wait(() => Loaded(25));
            var filtered = ReadsOf("/tv/live/insights?").Last();
            Check(filtered.EndsWith("/tv/live/insights?range=custom&tz=Asia%2FTokyo&from_date=2026-12-01&to_date=2026-12-15&user_id=7", StringComparison.Ordinal),
                $"{width}: the custom dates, zone and account are sent and the library is not: {filtered}");

            // ── Empty ────────────────────────────────────────
            data.LiveEmpty = true;
            await Open(Request(("tab", "livetv")));
            await Wait(() => Part("AdminInsightsLiveEmpty") is { ActualHeight: > 0 });
            await Task.Delay(300);
            Check(Cards().Take(2).All(id => Has(Part(id)!, "No Live sessions in this period.")) && Has(Part(Cards()[2])!, "No streams converted.") &&
                Has(Part(Cards()[3])!, "No failed sessions.") && Has(Part("AdminInsightsLiveSessions")!, "No Live sessions in this period.") &&
                Listed() == 0 && !MoreShown() && Has(Part("AdminInsightsLiveTile0")!, "0"), $"{width}: an empty window says so in each place");
            await CaptureAsync(frame, $"admin-insights-live-empty-{width}.png");
            data.LiveEmpty = false;

            // ── Totals that cannot be read ───────────────────
            data.FailLive = true;
            await Open(Request(("tab", "livetv")));
            await Wait(() => Error() != null);
            Check(Error() != null && Part("AdminInsightsLiveTile0") == null, $"{width}: totals that cannot be read show the load error in place of the tab");
            data.FailLive = false;
            await Click(Retry);
            await Wait(() => Loaded(25));
            Check(Error() == null && Listed() == 25, $"{width}: Retry reads the tab");
        }

        Check(frame.Navigate(typeof(Page)), "Insights can be left through the outer frame after using the Live tab");
        await Wait(() => !insights.IsLoaded);
        await Resize(1440);
        data.HasLiveTv = data.ServeCapabilities = data.LiveEmpty = false;
        data.LiveRevision = 0;
        navigation.Frame = null;
        server.RestartRequired = true;
        server.SessionCount = 3;
    }

    /// <summary>Synthetic GET /api/v2/admin/tv/live/insights and /history (official 8050e7785 schema): 40 sessions in pages of 25.</summary>
    private static class InsightsLiveData
    {
        private static readonly DateTimeOffset Newest = new(2026, 12, 25, 18, 30, 5, TimeSpan.Zero);

        private static string Iso(DateTimeOffset value) => value.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

        private static JsonObject Count(string code, int count, string? value = null)
        {
            var item = new JsonObject { ["code"] = code, ["count"] = count };
            if (value != null) item["value"] = value;
            return item;
        }

        public static string Summary(InsightsTabsState state)
        {
            var empty = state.LiveEmpty;
            var channels = new JsonArray();
            var names = new[] { ("101", "News One", 18200, 41), ("7", "The Extraordinarily Long Synthetic Documentary And Nature Channel Name That Keeps Going", 12100, 22),
                ("", "", 8400, 9), ("12", "Kids Club", 4200, 3), ("44", "Sports", 900, 2) };
            if (!empty)
                for (var index = 0; index < names.Length; index++)
                    channels.Add((JsonNode)new JsonObject
                    {
                        ["channel_id"] = "c" + index, ["channel_number"] = names[index].Item1, ["channel_name"] = names[index].Item2,
                        ["watched_seconds"] = names[index].Item3, ["sessions"] = names[index].Item4,
                    });
            return new JsonObject
            {
                ["from"] = Iso(Newest.AddDays(-30)), ["to"] = Iso(Newest), ["sessions"] = empty ? 0 : 1234 + state.LiveRevision, ["failed"] = empty ? 0 : 3,
                ["watched_seconds"] = empty ? 0 : 45300, ["viewers"] = empty ? 0 : 6, ["top_channels"] = channels,
                ["play_methods"] = empty ? new JsonArray() : new JsonArray(Count("copy", 900), Count("direct_stream", 210), Count("transcode", 121)),
                ["transcode_reasons"] = empty ? new JsonArray() : new JsonArray(Count("interlaced", 80), Count("audio_codec", 44),
                    Count("hevc_not_given", 20, "not_hdr"), Count("audio_channels", 9), Count("audio_channels", 4, "unknown")),
                ["failures"] = empty ? new JsonArray() : new JsonArray(Count("upstream_lost", 2), Count("limit_source", 1)),
            }.ToJsonString();
        }

        public static string History(string query, InsightsTabsState state)
        {
            var total = state.LiveEmpty ? 0 : 40;
            var skip = query.Contains("cursor=p2", StringComparison.Ordinal) ? 25 : 0;
            var items = new JsonArray(Enumerable.Range(0, total).Skip(skip).Take(25).Select(index => (JsonNode)Item(index, state.LiveRevision)).ToArray());
            var more = total > skip + 25;
            var page = new JsonObject { ["has_more"] = more };
            if (more) page["next_cursor"] = "p2";
            return new JsonObject { ["items"] = items, ["page"] = page }.ToJsonString();
        }

        private static JsonObject Item(int index, int revision)
        {
            var started = Newest.AddMinutes(-47 * index);
            var shape = index % 4;
            var item = new JsonObject
            {
                ["session_id"] = "s" + index, ["user_id"] = "7", ["profile_id"] = "p1", ["profile_name"] = shape == 1 ? "Movie Night In The Family Room" : "Den",
                ["channel_id"] = "c0", ["channel_number"] = shape == 3 ? "7" : "101",
                ["channel_name"] = shape == 3 ? "The Extraordinarily Long Synthetic Documentary And Nature Channel Name That Keeps Going" : "News One",
                ["programs"] = shape == 2 ? new JsonArray() : new JsonArray(
                    new JsonObject { ["program_id"] = "1", ["title"] = "Morning Report", ["from"] = Iso(started), ["seconds"] = 1800 },
                    new JsonObject { ["program_id"] = "2", ["title"] = "Midday", ["from"] = Iso(started.AddMinutes(30)), ["seconds"] = 1920 }),
                ["started_at"] = Iso(started), ["ended_at"] = Iso(started.AddMinutes(62)), ["watched_seconds"] = shape == 2 ? 0 : shape == 3 ? 15 : 3725,
                ["outcome"] = shape >= 2 ? "failed" : "watched", ["end_reason"] = shape == 2 ? "refused" : shape == 3 ? "upstream_lost" : "stopped",
                ["reasons"] = shape switch
                {
                    1 => new JsonArray(new JsonObject { ["code"] = "interlaced" }, new JsonObject { ["code"] = "audio_codec", ["value"] = "ac3" }),
                    3 => new JsonArray(new JsonObject { ["code"] = "hdr", ["value"] = "hlg" }, new JsonObject { ["code"] = "hevc_not_given", ["value"] = "not_hdr" }),
                    _ => new JsonArray(),
                },
                ["source"] = new JsonObject { ["interlaced"] = shape == 1 }, ["epochs"] = 1, ["redials"] = 0,
            };
            if (shape != 2) item["play_method"] = shape == 0 ? "copy" : "transcode";
            else item["refusal"] = "limit_source";
            var client = index == 3 && revision > 0 ? "Silo TV" : shape == 2 ? null : "Silo Android";
            if (client != null) item["client_name"] = client;
            return item;
        }
    }
}
