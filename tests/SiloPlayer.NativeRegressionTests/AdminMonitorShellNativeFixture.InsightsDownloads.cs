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
/// Insights › Downloads (official 8007b626d, #6964) over synthetic reads: a server without it, the wait for the capabilities and for the
/// first page, the table, "Load more", a Refresh, the three views, failed and empty reads, at 1440 and 560 wide. No live server, account or
/// user data.
/// </summary>
internal static partial class AdminMonitorShellNativeFixture
{
    private static async Task InsightsDownloadsAsync(Window window, Server server, AuthService auth, NavigationService navigation)
    {
        var data = server.Insights;
        server.SessionCount = 3;
        server.RestartRequired = false;
        auth.SetCurrentUser(new SiloPlayer.Core.Models.Auth.UserInfo { Id = "1", Username = "synthetic-admin", Role = "admin" });
        var frame = new Frame { Background = (Brush)Application.Current.Resources["AppBackgroundBrush"] };
        window.Content = frame;
        navigation.Frame = frame;
        AdminRouteRequest Request(params (string, string)[] query) =>
            new(AdminRoute.Insights, query.Length == 0 ? null : query.ToDictionary(pair => pair.Item1, pair => pair.Item2, StringComparer.Ordinal));
        frame.Navigate(typeof(AdminShellPage), Request(("tab", "bandwidth")));
        var shell = (AdminShellPage)frame.Content;
        var inner = (Frame)Field(shell, "_frame")!;
        var insights = (AdminInsightsPage)inner.Content;

        T? Find<T>(DependencyObject root, string id) where T : DependencyObject =>
            Descendants(root).OfType<T>().FirstOrDefault(element => AutomationProperties.GetAutomationId(element) == id);
        async Task Wait(Func<bool> condition, int milliseconds = 8000) => await Until(() => { try { return condition(); } catch (Exception) { return false; } }, milliseconds);
        bool Has(DependencyObject root, string text) => Descendants(root).OfType<TextBlock>().Any(label => label.Text == text && Shows(label));
        static bool Shows(DependencyObject node)
        {
            for (var current = node; current != null; current = VisualTreeHelper.GetParent(current))
                if (current is UIElement { Visibility: Visibility.Collapsed }) return false;
            return true;
        }
        int Reads() { lock (data.Calls) return data.Calls.Count(call => call.Contains("/media-transfers", StringComparison.Ordinal)); }
        string LastRead() { lock (data.Calls) return data.Calls.LastOrDefault(call => call.Contains("/media-transfers", StringComparison.Ordinal)) ?? ""; }
        string[] ReadsSince(int before) { lock (data.Calls) return data.Calls.Where(call => call.Contains("/media-transfers", StringComparison.Ordinal)).Skip(before).ToArray(); }
        async Task Resize(int width)
        {
            var scale = frame.XamlRoot?.RasterizationScale ?? 1;
            window.AppWindow.ResizeClient(new Windows.Graphics.SizeInt32((int)Math.Round(width * scale), (int)Math.Round(900 * scale)));
            await Task.Delay(350);
        }
        AdminActivityPage? Live() => Descendants(insights).OfType<AdminActivityPage>().FirstOrDefault();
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
        FrameworkElement? Table() => Find<FrameworkElement>(insights, "AdminInsightsDownloadsTable");
        ScrollViewer Sideways() => Descendants(Table()!).OfType<ScrollViewer>().First();
        Grid[] Rows() => Table() is { } table
            ? Descendants(table).OfType<Grid>().Where(grid => AutomationProperties.GetAutomationId(grid) == "AdminInsightsDownloadsRow").ToArray() : [];
        Grid? Row(string id) => Rows().FirstOrDefault(row => (string)row.Tag == id);
        int Listed() => Table() is { } table && Descendants(table).OfType<ItemsRepeater>().FirstOrDefault()?.ItemsSourceView is { } view ? view.Count : 0;
        Button? More() => Find<Button>(insights, "AdminInsightsDownloadsMore");
        bool MoreShown() => More() is { } more && Shows(more);
        Button? View(string name) => Find<Button>(insights, "AdminInsightsDownloadsView_" + name);
        Border? Error() => Find<Border>(insights, "AdminInsightsSectionError") is { } error && Shows(error) ? error : null;
        Button? Retry() => Error() is { } error ? Descendants(error).OfType<Button>().FirstOrDefault(button => AutomationProperties.GetName(button) == "Retry") : null;
        Rect Bounds(FrameworkElement element) => element.TransformToVisual(insights).TransformBounds(new Rect(0, 0, element.ActualWidth, element.ActualHeight));
        TextBlock? Title() => Descendants(insights).OfType<TextBlock>().FirstOrDefault(label => label.Text == "Downloads" && label.FontSize == 14 && label.FontWeight.Weight >= 700);
        async Task Loaded(int count) => await Wait(() => Listed() == count && Rows().Length > 0);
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

        foreach (var width in new[] { 1440, 560 })
        {
            await Resize(width);
            data.ServeCapabilities = true;
            data.Empty = data.FailDownloads = data.FailDownloadsNext = false;
            data.DownloadsRevision = 0;

            // ── A server without it ──────────────────────────
            data.HasDownloads = false;
            var reads = Reads();
            await Open(Request(("tab", "downloads")));
            await Wait(() => Live() is { IsLoaded: true });
            await Task.Delay(600);
            Check(Live() != null && Find<Button>(insights, "AdminInsightsTab_downloads")!.Visibility == Visibility.Collapsed && Reads() == reads &&
                shell.CurrentRequest.Get("tab") == "downloads",
                $"{width}: without the capability there is no Downloads tab, nothing is read and the location shows the live tab");

            // ── Waiting, then loading ────────────────────────
            data.HasDownloads = true;
            var capabilities = data.HoldCapabilities = new TaskCompletionSource();
            var first = data.HoldDownloads = new TaskCompletionSource();
            await Open(Request(("tab", "downloads")));
            await Wait(() => Find<FrameworkElement>(insights, "AdminInsightsCheckingDownloads") != null);
            Check(Find<FrameworkElement>(insights, "AdminInsightsCheckingDownloads") is { ActualHeight: 256 } && Reads() == reads,
                $"{width}: before the server has answered, the location waits on a 256px placeholder");
            capabilities.SetResult();
            data.HoldCapabilities = null;
            await Wait(() => Find<FrameworkElement>(insights, "AdminInsightsDownloadsSkeleton") is { ActualHeight: > 0 } && Title() is { ActualWidth: > 0 });
            await Task.Delay(300);
            var skeleton = Find<StackPanel>(insights, "AdminInsightsDownloadsSkeleton")!;
            Check(skeleton.Children.Count == 5 && skeleton.Children.OfType<FrameworkElement>().All(row => row.ActualHeight == 48), $"{width}: five 48px placeholder rows");
            var views = Find<FrameworkElement>(insights, "AdminInsightsDownloadsViews")!;
            var titleBefore = Bounds(Title()!);
            var viewsBefore = Bounds(views);
            var skeletonTop = Bounds(skeleton);
            await CaptureAsync(frame, $"insights-downloads-loading-{width}.png");
            first.SetResult();
            data.HoldDownloads = null;
            await Loaded(50);
            await Task.Delay(400);
            Check(Bounds(Title()!) == titleBefore && Bounds(views) == viewsBefore && Math.Abs(Bounds(Table()!).Y - skeletonTop.Y) < 1 &&
                Math.Abs(Bounds(Table()!).Width - skeletonTop.Width) < 1,
                $"{width}: the card's title and views stay where they were and the table takes the placeholders' place");

            // ── The tab and its table ────────────────────────
            var strip = AdminInsightsTabs.Shown(problems: false, downloads: true).Select(tab => tab.Wire()).ToList();
            Check(AutomationProperties.GetName(Find<Button>(insights, "AdminInsightsTab_downloads")!) == "Downloads" &&
                strip.IndexOf("downloads") == strip.IndexOf("bandwidth") + 1 && strip.IndexOf("ai") == strip.IndexOf("downloads") + 1 &&
                Bounds(Find<Button>(insights, "AdminInsightsTab_bandwidth")!).X < Bounds(Find<Button>(insights, "AdminInsightsTab_downloads")!).X &&
                Bounds(Find<Button>(insights, "AdminInsightsTab_downloads")!).X < Bounds(Find<Button>(insights, "AdminInsightsTab_ai")!).X,
                $"{width}: Downloads sits between Bandwidth and AI usage");
            Check(Find<FrameworkElement>(insights, "AdminInsightsFilter_allLibraries") == null && Find<FrameworkElement>(insights, "AdminInsightsFilter_allAccounts") != null &&
                Find<FrameworkElement>(insights, "AdminInsightsFilter_timezone") != null && Find<Button>(insights, "AdminInsightsRange_30d") != null,
                $"{width}: range, account and time zone filters; no library");
            Check(Has(insights, "Media files sent outside a playback session. The server measures each transfer and keeps history for up to 90 days.") &&
                new[] { "Started", "File", "Account", "App", "Sent", "Speed" }.All(label => Has(Table()!, label)) &&
                new[] { "All", "Active", "Playback speed" }.All(name => Descendants(views).OfType<Button>().Any(button => AutomationProperties.GetName(button) == name)) &&
                AutomationProperties.GetItemStatus(View("All")!) == "pressed", $"{width}: the card has its subtitle, three views and six columns");
            Check(LastRead().Contains("/media-transfers?range=30d&tz=", StringComparison.Ordinal) && LastRead().EndsWith("&limit=50", StringComparison.Ordinal),
                $"{width}: the first read sends the window and the page size only: {LastRead()}");
            var episode = Row("t0")!;
            Check(Has(episode, "Severance") && Has(episode, "Good News About Hell") && Has(episode, "Direct download") && Has(episode, "alex") && Has(episode, "203.0.113.10") &&
                Has(episode, "Silo Android") && Has(episode, "1.3.0") && Has(episode, "1.2 GB (4.7 GB file)") && Has(episode, "12 requests") &&
                Has(episode, "1.1× playback speed") && Has(episode, "At playback speed"), $"{width}: an episode's row says series, episode, kind, account, app, bytes and speed");
            var running = Row("t1")!;
            Check(Has(running, "Active") && Has(running, "Served by proxy") && Has(running, "812 MB") && Has(running, "1 request") && Has(running, "—"),
                $"{width}: a running transfer says Active, and one without a size or speed says what it has");
            Check(Has(Row("t2")!, "Silo app download") && Has(Row("t3")!, "Jellyfin download") && Has(Row("t4")!, "Other file request") && Has(Row("t4")!, "Unknown app"),
                $"{width}: every kind is named and a transfer without an app says Unknown app");
            var badges = Rows().SelectMany(row => Descendants(row).OfType<Border>())
                .Where(border => border.Child is TextBlock { Text: "Active" or "At playback speed" }).ToArray();
            Check(badges.Length > 1 && badges.All(border => border.CornerRadius.TopLeft <= border.ActualHeight / 2 + 0.5),
                $"{width}: the badges are pills, not ellipses");
            var cut = new List<string>();
            foreach (var row in Rows())
                foreach (var cell in row.Children.OfType<Border>().Where(border => Grid.GetColumn(border) is 0 or 4 or 5))
                    foreach (var label in Descendants(cell).OfType<TextBlock>().Where(Shows))
                        if (label.IsTextTrimmed || label.ActualHeight > 22 || label.ActualWidth > cell.ActualWidth - 24 + 0.5) cut.Add($"{row.Tag}: {label.Text}");
            Check(cut.Count == 0, $"{width}: start times, amounts and speeds are on one line and whole: {string.Join(" | ", cut.Take(4))}");
            var columns = Rows()[0].ColumnDefinitions.Select(column => column.Width.Value).ToArray();
            Check(Rows().All(row => row.ColumnDefinitions.Select(column => column.Width.Value).SequenceEqual(columns)), $"{width}: every row shares one set of columns");
            if (width >= 1024) Check(Sideways().ScrollableWidth < 1, $"{width}: the table fits its card");
            else Check(Sideways().ScrollableWidth > 1 && Bounds(Table()!).Right <= insights.ActualWidth + 0.5, $"{width}: the table scrolls sideways inside its card");
            Check(MoreShown() && AutomationProperties.GetName(More()!) == "Load more", $"{width}: a list with a next page offers Load more");
            await CaptureAsync(frame, $"insights-downloads-{width}.png");
            if (width < 1024)
            {
                Sideways().ChangeView(Sideways().ScrollableWidth, null, null, true);
                await Task.Delay(300);
                await CaptureAsync(frame, $"insights-downloads-{width}-right.png");
                Sideways().ChangeView(0, null, null, true);
            }

            // ── Load more ────────────────────────────────────
            await ToBottom();
            var last = Row("t49");
            Check(last != null && MoreShown(), $"{width}: the end of the first page is reached");
            More()!.Focus(FocusState.Keyboard);
            await Task.Delay(300);
            var offset = Scroll().VerticalOffset;
            var next = data.HoldDownloads = new TaskCompletionSource();
            reads = Reads();
            await Click(More);
            await Wait(() => More() is { IsEnabled: false });
            Check(More() is { IsEnabled: false } busy && AutomationProperties.GetName(busy) == "Loading…" &&
                ReferenceEquals(FocusManager.GetFocusedElement(frame.XamlRoot), busy) && Math.Abs(Scroll().VerticalOffset - offset) < 2,
                $"{width}: while the next page is read the button says so, keeps the focus and the page stays put");
            await CaptureAsync(frame, $"insights-downloads-loading-more-{width}.png");
            next.SetResult();
            data.HoldDownloads = null;
            await Wait(() => Listed() == 80);
            await Task.Delay(500);
            Check(Listed() == 80 && ReadsSince(reads) is [var only] && only.EndsWith("&limit=50&cursor=p2", StringComparison.Ordinal),
                $"{width}: Load more reads the next cursor once: {LastRead()}");
            Check(Math.Abs(Scroll().VerticalOffset - offset) < 2 && ReferenceEquals(Row("t49"), last) && !MoreShown(),
                $"{width}: the rows are added under the ones shown, nothing above them moves and the button goes on the last page ({offset:0} to {Scroll().VerticalOffset:0})");
            await ToBottom();
            Check(Row("t79") != null && Rows().Length < 80, $"{width}: only the rows near the view are built ({Rows().Length} of 80)");
            await CaptureAsync(frame, $"insights-downloads-end-{width}.png");

            // ── Refresh ──────────────────────────────────────
            await ToTop();
            await Wait(() => Row("t0") != null && Row("t3") != null);
            var unchanged = Row("t0");
            var changed = Row("t3");
            data.DownloadsRevision = 1;
            reads = Reads();
            await Click(() => Find<Button>(insights, "AdminInsightsRefresh"));
            await Wait(() => Has(Row("t3")!, "99 requests"));
            await Task.Delay(700);
            var again = ReadsSince(reads);
            Check(again.Length == 2 && again[0].EndsWith("&limit=50", StringComparison.Ordinal) && again[1].EndsWith("&cursor=p2", StringComparison.Ordinal) &&
                !again.Any(call => call.Contains("refresh=", StringComparison.Ordinal)), $"{width}: Refresh reads as many pages as were on screen, without a refresh flag");
            Check(Listed() == 80 && ReferenceEquals(Row("t0"), unchanged) && !ReferenceEquals(Row("t3"), changed) && Scroll().VerticalOffset < 1,
                $"{width}: only the row that changed is drawn again");

            // ── A failed Refresh ─────────────────────────────
            data.FailDownloads = true;
            await Click(() => Find<Button>(insights, "AdminInsightsRefresh"));
            await Wait(() => Error() != null);
            await ToBottom();
            Check(Error() != null && Listed() == 80 && !MoreShown() && !Descendants(insights).OfType<TextBlock>().Any(label => label.Text.StartsWith("Failed to load insights. ", StringComparison.Ordinal)),
                $"{width}: a failed Refresh keeps the rows and says so once, under the table");
            await CaptureAsync(frame, $"insights-downloads-refresh-failed-{width}.png");
            data.FailDownloads = false;
            await Click(Retry);
            await Wait(() => Error() == null);
            Check(Error() == null && Listed() == 80, $"{width}: its Retry reads the list again");

            // ── A failed next page ───────────────────────────
            await Open(Request(("tab", "downloads")));
            await Loaded(50);
            data.FailDownloadsNext = true;
            await ToBottom();
            await Click(More);
            await Wait(() => Error() != null);
            await ToBottom();
            Check(Error() != null && Listed() == 50 && !MoreShown(), $"{width}: a failed next page keeps the rows and offers Retry under them");
            await CaptureAsync(frame, $"insights-downloads-more-failed-{width}.png");
            data.FailDownloadsNext = false;
            reads = Reads();
            await Click(Retry);
            await Wait(() => Listed() == 80);
            Check(Listed() == 80 && Error() == null && ReadsSince(reads) is [var retried] && retried.EndsWith("&cursor=p2", StringComparison.Ordinal),
                $"{width}: Retry reads that page again");

            // ── Views ────────────────────────────────────────
            await ToTop();
            var speed = data.HoldDownloads = new TaskCompletionSource();
            await Click(() => View("PlaybackSpeed"));
            await Wait(() => Find<FrameworkElement>(insights, "AdminInsightsDownloadsSpeedNote") is { Visibility: Visibility.Visible } && Reads() > 0 &&
                LastRead().Contains("at_playback_speed=true", StringComparison.Ordinal));
            await Task.Delay(200);
            Check(Listed() == 80 && AutomationProperties.GetItemStatus(View("PlaybackSpeed")!) == "pressed", $"{width}: the rows stay while another view is read");
            speed.SetResult();
            data.HoldDownloads = null;
            await Wait(() => Listed() == 12);
            await Task.Delay(300);
            Check(Listed() == 12 && Rows().All(row => Has(row, "At playback speed")) && !MoreShown() &&
                Has(insights, "Transfers that ran at least 5 minutes at 0.5× to 2× playback speed. Streaming looks like this, and so does a download over a connection near the file’s bitrate. This is a hint, not proof."),
                $"{width}: Playback speed lists those transfers under its note");
            await CaptureAsync(frame, $"insights-downloads-playback-speed-{width}.png");
            View("Active")!.Focus(FocusState.Keyboard);
            await Click(() => View("Active"));
            await Wait(() => Listed() == 2);
            await Task.Delay(300);
            Check(Listed() == 2 && LastRead().Contains("active=true", StringComparison.Ordinal) && !LastRead().Contains("at_playback_speed", StringComparison.Ordinal) &&
                Rows().All(row => Has(row, "Active")) && Find<FrameworkElement>(insights, "AdminInsightsDownloadsSpeedNote")!.Visibility == Visibility.Collapsed,
                $"{width}: Active lists the running transfers and drops the note");
            Check(FocusManager.GetFocusedElement(frame.XamlRoot) is Button focused && AutomationProperties.GetAutomationId(focused) == "AdminInsightsDownloadsView_Active",
                $"{width}: the chosen view keeps the focus");

            // ── Location filters ─────────────────────────────
            await Open(Request(("tab", "downloads"), ("tz", "Asia/Tokyo"), ("library_id", "4"), ("user_id", "7"), ("range", "7d")));
            await Loaded(50);
            var tokyo = DateTimeDisplay.ZonedTimestampFormatter()(TimeZoneInfo.ConvertTime(InsightsDownloadsData.Newest, TimeZoneInfo.FindSystemTimeZoneById("Asia/Tokyo")));
            Check(Has(Row("t0")!, tokyo), $"{width}: start times are shown in the chosen time zone ({tokyo})");
            Check(LastRead().Contains("range=7d&tz=Asia%2FTokyo&user_id=7&limit=50", StringComparison.Ordinal) && !LastRead().Contains("library_id", StringComparison.Ordinal),
                $"{width}: the account is sent and the library is not: {LastRead()}");

            // ── Empty ────────────────────────────────────────
            data.Empty = true;
            await Open(Request(("tab", "downloads")));
            await Wait(() => Has(insights, "No downloads in this period"));
            Check(Has(insights, "No downloads in this period") && !MoreShown() && Listed() == 0, $"{width}: an empty window says so");
            await CaptureAsync(frame, $"insights-downloads-empty-{width}.png");
            await Open(Request(("tab", "downloads"), ("user_id", "7")));
            await Wait(() => Has(insights, "No matching downloads in this period"));
            Check(Has(insights, "No matching downloads in this period"), $"{width}: an empty account says nothing matches");
            data.Empty = false;

            // ── A failed first read ──────────────────────────
            data.FailDownloads = true;
            await Open(Request(("tab", "downloads")));
            await Wait(() => Error() != null);
            Check(Error() != null && Title() != null && View("All") != null && Listed() == 0 && !MoreShown(), $"{width}: a failed first read shows the load error inside the card");
            await CaptureAsync(frame, $"insights-downloads-failed-{width}.png");
            data.FailDownloads = false;
            await Click(Retry);
            await Loaded(50);
            Check(Error() == null && Listed() == 50, $"{width}: Retry reads the list");
        }

        // A second capability failure must not offer Retry while Refresh still awaits account options.
        int CapabilityReads() { lock (data.Calls) return data.Calls.Count(call => call.EndsWith("/insights/capabilities", StringComparison.Ordinal)); }
        data.FailNextAccounts = data.FailCapabilities = true;
        await Open(Request(("tab", "downloads"), ("person", "7")));
        var options = Field(insights, "_accountOptions")!;
        string? AccountStatus() => options.GetType().GetProperty("Status")!.GetValue(options)?.ToString();
        await Wait(() => AccountStatus() == "Failed" && Retry() is { IsEnabled: true });
        Check(AccountStatus() == "Failed" && Retry() is { IsEnabled: true }, "both account and capability reads failed before Retry");
        var accounts = data.HoldAccounts = new TaskCompletionSource();
        var probes = CapabilityReads();
        await Click(Retry);
        bool FailedAgain() => CapabilityReads() > probes && Field(insights, "_capabilitiesError") is string && AccountStatus() == "Loading";
        await Wait(() => FailedAgain() && Retry() is { IsLoaded: true, IsEnabled: false });
        Check(FailedAgain() && Retry() is { IsEnabled: false } && Refresh() is { IsEnabled: false },
            "the new capability error keeps Retry disabled while accounts are pending");
        data.FailCapabilities = false;
        data.HoldAccounts = null;
        accounts.SetResult();
        await Wait(() => Refresh() is { IsEnabled: true } && Retry() is { IsEnabled: true });
        Check(Retry() is { IsEnabled: true }, "Retry becomes available when Refresh finishes");
        probes = CapabilityReads();
        await Click(Retry);
        await Wait(() => CapabilityReads() > probes && Table() != null);
        Check(CapabilityReads() == probes + 1 && Table() != null, "enabled Retry probes capabilities again and opens Downloads");

        // A deep link must not open the title with Activity's filters while capabilities are pending.
        string[] DetailReads()
        {
            lock (data.Calls) return data.Calls.Where(call => call.Contains("/insights/titles/download-detail?", StringComparison.Ordinal)).ToArray();
        }
        var gate = data.HoldCapabilities = new TaskCompletionSource();
        await Open(Request(("tab", "downloads"), ("title", "download-detail"), ("user_id", "7"), ("library_id", "4")));
        await Wait(() => insights.IsLoaded && Find<FrameworkElement>(insights, "AdminInsightsCheckingDownloads") != null);
        Check(DetailReads().Length == 0 && Field(insights, "_panel") == null, "Downloads waits for capabilities before mounting the detail panel");
        data.FailCapabilities = true;
        data.HoldCapabilities = null;
        gate.SetResult();
        await Wait(() => Retry() is { IsEnabled: true });
        Check(DetailReads().Length == 0 && Field(insights, "_panel") == null && Live() == null && Refresh() is { IsEnabled: true },
            "a failed capability check leaves the Downloads detail closed and Refresh accessible");
        data.FailCapabilities = false;
        await Click(Retry);
        await Wait(() => DetailReads().Length != 0);
        Check(DetailReads() is [var detail] && detail.Contains("&user_id=7", StringComparison.Ordinal) && !detail.Contains("library_id", StringComparison.Ordinal),
            "the title is read once for the Downloads account without the hidden library");

        await Open(Request(("tab", "downloads")));
        await Loaded(50);
        async Task Remount()
        {
            await Click(() => Find<Button>(insights, "AdminInsightsTab_bandwidth"));
            await Wait(() => Table() == null);
            await Click(() => Find<Button>(insights, "AdminInsightsTab_downloads"));
            await Loaded(50);
        }
        var before = Reads();
        var detached = new WeakReference(Field(insights, "_tab")!);
        await Remount();
        for (var pass = 0; pass < 5 && detached.IsAlive; pass++)
        {
            await Task.Delay(100);
            GC.Collect();
        }
        Check(!detached.IsAlive && Reads() == before, "the visit reuses cached Downloads data without retaining the detached tab");

        // The old transport is still unwinding when the new tab takes over the same cached result.
        var cancelled = data.HoldDownloads = new TaskCompletionSource();
        var delay = data.HoldDownloadsCancellation = new TaskCompletionSource();
        await Click(More);
        await Wait(() => Reads() > before && More() is { IsEnabled: false });
        await Remount();
        Check(Reads() == before + 1 && MoreShown() && More() is { IsEnabled: true }, "returning before cancellation settles restores Load more immediately");
        data.HoldDownloads = data.HoldDownloadsCancellation = null;
        delay.SetResult();
        cancelled.SetResult();

        // Refresh first: no continuation may start against the list being replaced.
        Button? Refresh() => Find<Button>(insights, "AdminInsightsRefresh");
        before = Reads();
        var refresh = data.HoldDownloads = new TaskCompletionSource();
        await Click(Refresh);
        await Wait(() => Reads() > before && More() is { IsEnabled: false });
        Check(MoreShown() && More() is { IsEnabled: false } && Listed() == 50, "a held Refresh disables Load more");
        data.HoldDownloads = null;
        refresh.SetResult();
        await Wait(() => More() is { IsEnabled: true } && Refresh() is { IsEnabled: true });
        Check(Reads() == before + 1 && More() is { IsEnabled: true }, "Load more is available on the replacement list");

        // Load more first: Refresh must wait for the append and replay both pages.
        before = Reads();
        var append = data.HoldDownloads = new TaskCompletionSource();
        await Click(More);
        await Wait(() => Reads() > before);
        await Click(Refresh);
        await Wait(() => Refresh() is { IsEnabled: false });
        Check(Reads() == before + 1 && LastRead().EndsWith("&cursor=p2", StringComparison.Ordinal), "Refresh waits for the pending continuation");
        data.HoldDownloads = null;
        append.SetResult();
        await Wait(() => Refresh() is { IsEnabled: true } && Listed() == 80);
        Check(Listed() == 80 && ReadsSince(before) is [_, var start, var end] && start.EndsWith("&limit=50", StringComparison.Ordinal) &&
            end.EndsWith("&cursor=p2", StringComparison.Ordinal), "Refresh retains the depth committed by Load more");

        Check(frame.Navigate(typeof(Page)), "Insights can be left through the outer frame after using Downloads");
        await Wait(() => !insights.IsLoaded);
        await Resize(1440);
        data.HasDownloads = data.ServeCapabilities = data.Empty = data.FailDownloads = data.FailDownloadsNext = false;
        data.DownloadsRevision = 0;
        navigation.Frame = null;
        server.RestartRequired = true;
        server.SessionCount = 3;
    }

    /// <summary>Synthetic GET /api/v2/admin/media-transfers (official 8007b626d schema): 80 transfers in pages of 50, two of them running.</summary>
    private static class InsightsDownloadsData
    {
        public static readonly DateTimeOffset Newest = new(2026, 12, 25, 18, 30, 5, TimeSpan.Zero);

        private static string Iso(DateTimeOffset value) => value.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

        public static string Page(string query, InsightsTabsState state)
        {
            var all = Enumerable.Range(0, state.Empty ? 0 : 80)
                .Where(index => !query.Contains("active=true", StringComparison.Ordinal) || index % 40 == 1)
                .Where(index => !query.Contains("at_playback_speed=true", StringComparison.Ordinal) || index % 7 == 0)
                .ToArray();
            var skip = query.Contains("cursor=p2", StringComparison.Ordinal) ? 50 : 0;
            var items = new JsonArray(all.Skip(skip).Take(50).Select(index => (JsonNode)Item(index, state.DownloadsRevision)).ToArray());
            var more = all.Length > skip + 50;
            var page = new JsonObject { ["has_more"] = more };
            if (more) page["next_cursor"] = "p2";
            return new JsonObject { ["items"] = items, ["page"] = page }.ToJsonString();
        }

        private static JsonObject Item(int index, int revision)
        {
            var started = Newest.AddMinutes(-47 * index);
            var shape = index < 5 ? index : 5 + index % 3;
            var active = index % 40 == 1;
            var atSpeed = index % 7 == 0;
            var item = new JsonObject
            {
                ["id"] = "t" + index, ["user_id"] = "7", ["username"] = shape == 2 ? "" : shape == 3 ? "a-very-long-account-name-for-the-family-room-television" : "alex",
                ["media_file_id"] = (100 + index).ToString(CultureInfo.InvariantCulture),
                ["media_title"] = shape switch
                {
                    0 => "Good News About Hell",
                    2 => "The Lord of the Rings: The Return of the King (Extended Edition with Every Appendix)",
                    4 => "",
                    _ => "Dune: Part Two",
                },
                ["kind"] = shape switch { 0 => "direct_download", 1 => "proxy_download", 2 => "managed_download", 3 => "jellyfin_download", 4 => "other", _ => "direct_download" },
                ["file_size"] = shape == 1 ? null : JsonValue.Create(4_700_000_000L),
                ["bytes_sent"] = shape == 1 ? 812_000_000L : 1_200_000_000L,
                ["request_count"] = index == 3 && revision > 0 ? 99 : shape == 1 ? 1 : 12,
                ["active"] = active, ["open_requests"] = active ? 1 : 0,
                ["started_at"] = Iso(started), ["last_byte_at"] = Iso(started.AddSeconds(95 * (index % 30 + 1))),
                ["ended_at"] = active ? null : JsonValue.Create(Iso(started.AddSeconds(95 * (index % 30 + 1)))),
                ["playback_pace"] = shape == 1 ? null : JsonValue.Create(atSpeed ? 1.1 : 42.0),
                ["at_playback_speed"] = atSpeed,
            };
            if (shape == 0) item["series_title"] = "Severance";
            if (shape != 4)
            {
                item["client_ip"] = "203.0.113." + (10 + index);
                item["user_agent"] = shape == 2
                    ? "Mozilla/5.0 (Linux; Android 14; Pixel 9 Pro XL Build/AP2A.240905.003) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/129.0 Mobile"
                    : "SiloAndroid/1.3.0";
                if (shape != 1)
                {
                    item["client_name"] = "Silo Android";
                    item["client_version"] = "1.3.0";
                }
            }
            return item;
        }
    }
}
