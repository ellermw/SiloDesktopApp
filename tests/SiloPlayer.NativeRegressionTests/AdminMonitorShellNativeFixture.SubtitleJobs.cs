using System.Collections.Concurrent;
using System.Net;
using System.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using SiloPlayer.Controls;
using SiloPlayer.Core.Models.Auth;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Admin;
using SiloPlayer.Helpers;
using SiloPlayer.Services;
using SiloPlayer.Views.Admin;

internal static partial class AdminMonitorShellNativeFixture
{
    private sealed class SubtitleJobsWire
    {
        internal const string Path = "/api/v2/admin/subtitle-jobs";
        internal const string JobId = "9007199254740993";
        internal const string JobTitle = "Synthetic Series";
        internal ConcurrentQueue<string> Calls { get; } = new();
        internal volatile HttpStatusCode CapabilityStatus = HttpStatusCode.NotFound;
        internal volatile HttpStatusCode QueueStatus = HttpStatusCode.OK;
        internal volatile HttpStatusCode HistoryStatus = HttpStatusCode.OK;
        internal volatile HttpStatusCode CancelStatus = HttpStatusCode.NoContent;
        internal volatile bool Cancelled;
        internal TaskCompletionSource? HoldQueue;
        internal TaskCompletionSource? HoldCancel;

        internal async Task<HttpResponseMessage> RespondAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var uri = request.RequestUri!;
            Calls.Enqueue(request.Method + " " + uri.PathAndQuery);
            if (uri.AbsolutePath == Path + "/capabilities")
                return Json("""{"state":"available","available":true,"allowed":true}""", CapabilityStatus);
            if (uri.AbsolutePath == Path + "/history")
                return Json(uri.Query == "?period=week"
                    ? """{"recent":[],"completed":0,"failed":0,"languages":[]}"""
                    : """{"recent":[{"id":"5","media_file_id":"55","title":"Earlier result","requester":"Ada","kind":"proofread","status":"future_outcome","language":"en-GB","progress":1,"updated_at":"2026-01-02T03:04:05.678Z"}],"completed":4,"failed":2,"languages":[{"language":"","completed":3},{"language":"de","completed":1}]}""",
                    HistoryStatus);
            if (uri.AbsolutePath == Path + "/" + JobId + "/cancel" && request.Method == HttpMethod.Post)
            {
                if (HoldCancel is { } held) await held.Task.WaitAsync(ct);
                if (CancelStatus == HttpStatusCode.NoContent) Cancelled = true;
                return new HttpResponseMessage(CancelStatus);
            }
            if (uri.AbsolutePath != Path || !uri.Query.StartsWith("?limit=10", StringComparison.Ordinal))
                return Json("{}", HttpStatusCode.NotFound);
            if (HoldQueue is { } queue) await queue.Task.WaitAsync(ct);
            if (QueueStatus != HttpStatusCode.OK) return Json("{}", QueueStatus);
            if (uri.Query.Contains("&cursor=opaque%2F%2B", StringComparison.Ordinal))
                return Json("""{"items":[{"id":"60","media_file_id":"60","title":"Next-page job","requester":"","kind":"translate","status":"pending","language":"fr","progress":0}],"page":{"has_more":false}}""");
            if (Cancelled) return Json("""{"items":[],"total":0,"page":{"has_more":false}}""");
            return Json("""
                {"items":[
                 {"id":"9007199254740993","media_file_id":"42","title":"Synthetic Series","season":2,"episode":3,"requester":"Ada","kind":"transcribe_translate","status":"running","language":"de","progress":0.42},
                 {"id":"44","media_file_id":"44","title":"","requester":"","kind":"transcribe","status":"pending","language":"","progress":0},
                 {"id":"45","media_file_id":"45","title":"Third compact job","requester":"Bo","kind":"transcribe","status":"pending","language":"","progress":0},
                 {"id":"46","media_file_id":"46","title":"Fourth job","requester":"Bo","kind":"translate","status":"running","language":"fr","progress":0.2}],
                 "total":12,"page":{"has_more":true,"next_cursor":"opaque/+"}}
                """);
        }

        private static HttpResponseMessage Json(string body, HttpStatusCode status = HttpStatusCode.OK) =>
            new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

        internal int HistoryReads => Calls.Count(text => text.StartsWith("GET " + Path + "/history?", StringComparison.Ordinal));
        internal int CancelPosts => Calls.Count(text => text.StartsWith("POST ", StringComparison.Ordinal));
    }

    private static async Task SubtitleJobsAsync(Window window, Server server, AuthService auth, ServerActivityStore store,
        NavigationService navigation, ToastService toast)
    {
        var wire = server.SubtitleJobs = new SubtitleJobsWire();
        auth.SelectProfile("p1", null, new Profile { Id = "p1", Name = "Primary", IsPrimary = true });
        auth.SetCurrentUser(new UserInfo { Id = "1", Username = "synthetic-admin", Role = "admin" });
        var frame = new Frame { Background = (Brush)Application.Current.Resources["AppBackgroundBrush"] };
        var notifications = new ToastContainer();
        var host = new Grid { Children = { frame, notifications } };
        window.Content = host;
        navigation.Frame = frame;
        toast.Register(notifications, frame.DispatcherQueue);
        await Resize(1440);
        frame.Navigate(typeof(AdminShellPage), new AdminRouteRequest(AdminRoute.Insights));
        var shell = (AdminShellPage)frame.Content;
        var inner = (Frame)Field(shell, "_frame")!;
        var indicator = (ServerActivityButton)Field(shell, "_desktopActivity")!;
        var popover = (StackPanel)Field(indicator, "_popover")!;
        var trigger = (Button)Field(indicator, "_trigger")!;
        var flyout = (Flyout)Field(indicator, "_flyout")!;

        T? Find<T>(DependencyObject root, string id) where T : FrameworkElement =>
            Descendants(root).OfType<T>().FirstOrDefault(element => AutomationProperties.GetAutomationId(element) == id);
        T? OnPage<T>(string id) where T : FrameworkElement => Find<T>((DependencyObject)inner.Content, id);
        bool Text(DependencyObject root, string value) => Descendants(root).OfType<TextBlock>().Any(item => item.Text == value);
        bool Shows(string value) => Text((DependencyObject)inner.Content, value);
        Button? Toggle() => OnPage<Button>("AdminSubtitleJobsToggle");
        void VerifyProgress(FrameworkElement root, string layout)
        {
            root.UpdateLayout();
            var progress = Descendants(root).OfType<ProgressBar>().FirstOrDefault(bar => Math.Abs(bar.Value - 42) < .01);
            var fill = progress == null ? null : Descendants(progress).OfType<Microsoft.UI.Xaml.Shapes.Rectangle>()
                .FirstOrDefault(rectangle => rectangle.Name == "DeterminateProgressBarIndicator");
            Check(progress is { ActualWidth: > 0 and <= 512 } && fill is { ActualHeight: >= 3.5 and <= 4.5 } &&
                Math.Abs(fill.ActualWidth / progress.ActualWidth - .42) < .015, layout + " paints the four-pixel job bar at 42%");
        }
        async Task Click(string id)
        {
            await Until(() => OnPage<Button>(id) is { IsEnabled: true, IsLoaded: true });
            var button = OnPage<Button>(id);
            if (button is not { IsEnabled: true, IsLoaded: true }) throw new InvalidOperationException("Expected native control " + id);
            Invoke(button);
        }
        async Task Resize(int width)
        {
            var scale = host.XamlRoot?.RasterizationScale ?? 1;
            window.AppWindow.ResizeClient(new((int)Math.Round(width * scale), (int)Math.Round(900 * scale)));
            await Task.Delay(225);
        }

        try
        {
            await Until(() => inner.Content is AdminInsightsPage { IsLoaded: true } && Field(inner.Content, "_subtitleJobs") != null);
            await store.RefreshSubtitleJobsAsync();
            var mountedPanel = (Border)Field(Field(inner.Content, "_subtitleJobs")!, "_view")!;
            Check(mountedPanel.Visibility == Visibility.Collapsed && AutomationProperties.GetAutomationId(mountedPanel) == "AdminSubtitleJobsPanel",
                "older servers hide the collapsed panel");
            Check(!wire.Calls.Any(call => call.StartsWith("GET " + SubtitleJobsWire.Path + "?", StringComparison.Ordinal)) &&
                wire.HistoryReads == 0, "older-server probe does not read the queue or history");
            Check(AdminShellPage.TryOpenHref(AdminSubtitleJobsPresentation.Href) is { OpensRoute: true }, "the subtitle jobs deep link resolves");
            await Until(() => Shows("Couldn’t load subtitle jobs."));
            Check(Shows("Couldn’t load subtitle jobs.") && shell.CurrentRequest.Get("view") == "subtitle-jobs",
                "an expanded deep link on an old server reports the load problem");

            wire.CapabilityStatus = HttpStatusCode.OK;
            var queue = wire.HoldQueue = new(TaskCreationOptions.RunContinuationsAsynchronously);
            await Click("AdminInsightsRefresh");
            await Until(() => OnPage<FrameworkElement>("AdminSubtitleJobsLoading") is { IsLoaded: true });
            Check(OnPage<FrameworkElement>("AdminSubtitleJobsLoading") is { IsLoaded: true } && wire.HistoryReads == 0,
                "expanded initial queue shows loading and defers history");
            await CaptureAsync(frame, "subtitle-jobs-loading.png");
            wire.QueueStatus = wire.HistoryStatus = HttpStatusCode.ServiceUnavailable;
            queue.TrySetResult();
            await Until(() => Shows("Couldn\u2019t load subtitle job history.") &&
                OnPage<Button>("AdminInsightsRefresh")?.IsEnabled == true);
            var missed = wire.HistoryReads;
            var retry = wire.HoldQueue = new(TaskCreationOptions.RunContinuationsAsynchronously);
            wire.QueueStatus = wire.HistoryStatus = HttpStatusCode.OK;
            var refreshing = store.RefreshSubtitleJobsAsync();
            await Until(() => OnPage<FrameworkElement>("AdminSubtitleJobsLoading") is { IsLoaded: true });
            // Let the real one-shot tick fire while the queue retry is in flight.
            var historyPoll = (Microsoft.UI.Dispatching.DispatcherQueueTimer)Field(Field(inner.Content, "_subtitleJobs")!, "_historyPoll")!;
            historyPoll.Stop();
            historyPoll.Interval = TimeSpan.FromMilliseconds(25);
            historyPoll.Start();
            await Until(() => !historyPoll.IsRunning);
            historyPoll.Interval = TimeSpan.FromMinutes(1);
            Check(wire.HistoryReads == missed, "history waits while the first queue page is retrying");
            retry.TrySetResult();
            await refreshing;
            await Until(() => Shows("Synthetic Series · S02E03") && Shows("Earlier result"));
            Check(wire.HistoryReads > missed && !Shows("Couldn\u2019t load subtitle job history."),
                "history resumes automatically after a missed tick and a transient queue outage");
            Check(Shows("Synthetic Series · S02E03") && Shows("Requested by Ada") && Shows("42%") && Shows("File 44"),
                "episode title, progress, requester and file fallback render");
            Check(Shows("proofread · English (United Kingdom)") && Shows("future_outcome") &&
                Shows("Top languages by completed jobs"), "history renders counts, languages and unknown values");
            Check(AutomationProperties.GetName(Toggle()!) == "AI subtitle jobs 12" &&
                indicator.CurrentView.SubtitleJobCount == 12, "the panel and Server Activity share the first-page total");
            await CaptureAsync(OnPage<Border>("AdminSubtitleJobsPanel")!, "subtitle-jobs-desktop.png");
            VerifyProgress(OnPage<Border>("AdminSubtitleJobsPanel")!, "Desktop");
            await Resize(560);
            var panel = OnPage<Border>("AdminSubtitleJobsPanel")!;
            Check(panel.ActualWidth > 0 && panel.ActualWidth <= frame.ActualWidth &&
                OnPage<Button>("AdminSubtitleCancel_" + SubtitleJobsWire.JobId) is { ActualWidth: > 0 }, "the narrow panel fits and retains cancellation controls");
            await CaptureAsync(panel, "subtitle-jobs-narrow.png");
            VerifyProgress(panel, "Narrow");
            await Resize(1440);

            await Click("AdminSubtitleJobsNext");
            await Until(() => Shows("Next-page job"));
            Check(Shows("Next-page job") && AutomationProperties.GetName(Toggle()!) == "AI subtitle jobs" &&
                indicator.CurrentView.SubtitleJobCount == 12, "the continuation uses the opaque cursor and omits the panel's first-page count");
            await Click("AdminSubtitleJobsPrevious");
            await Until(() => Shows("Synthetic Series · S02E03"));
            Check(AutomationProperties.GetName(Toggle()!) == "AI subtitle jobs 12",
                "returning to the first page restores its total and accessible name");
            var period = OnPage<ComboBox>("AdminSubtitleJobsPeriod")!;
            period.SelectedIndex = 1;
            await Until(() => Shows("No completed or failed jobs in this period."));
            Check(wire.Calls.Contains("GET " + SubtitleJobsWire.Path + "/history?period=week") &&
                Shows("No completed or failed jobs in this period."), "changing period reads the weekly report and shows its empty state");
            await Click("AdminSubtitleJobsToggle");
            var historyReads = wire.HistoryReads;
            await Click("AdminInsightsRefresh");
            await Until(() => OnPage<Button>("AdminInsightsRefresh")?.IsEnabled == true);
            Check(wire.HistoryReads == historyReads && !Shows("Synthetic Series · S02E03"), "collapsed activity refresh skips history and hides rows");

            flyout.ShowAt(trigger);
            await Until(() => flyout.IsOpen && Find<Border>(popover, "ServerActivitySubtitleJobs") is { IsLoaded: true } loaded &&
                Text(loaded, "Third compact job"));
            var section = Find<Border>(popover, "ServerActivitySubtitleJobs");
            Check(section != null && Text(section, "Third compact job") && !Text(section, "Fourth job"),
                "Server Activity shows only the first three jobs");
            if (section == null) throw new InvalidOperationException("The subtitle job popover section did not appear.");
            await CaptureAsync(section, "subtitle-jobs-popover.png");
            VerifyProgress(section, "Server Activity");
            section = Find<Border>(popover, "ServerActivitySubtitleJobs") ?? throw new InvalidOperationException("Lost the open subtitle job popover.");
            Invoke(Descendants(section).OfType<Button>().Single(button =>
                AutomationProperties.GetName(button) == "View all AI subtitle jobs"));
            await Until(() => !flyout.IsOpen && Shows("Synthetic Series · S02E03"));
            Check(shell.CurrentRequest.Get("view") == "subtitle-jobs" && !flyout.IsOpen,
                "the popover opens the expanded Insights section and closes");

            period = OnPage<ComboBox>("AdminSubtitleJobsPeriod")!;
            period.SelectedIndex = 2;
            await Until(() => Shows("Earlier result"));
            wire.HistoryStatus = HttpStatusCode.ServiceUnavailable;
            await Click("AdminInsightsRefresh");
            await Until(() => Shows("Couldn’t load subtitle job history."));
            Check(Shows("Earlier result") && Shows("Couldn’t load subtitle job history."),
                "a transient history error keeps the last outcomes visible");
            await Until(() => OnPage<Button>("AdminInsightsRefresh")?.IsEnabled == true);
            wire.HistoryStatus = HttpStatusCode.Forbidden;
            await Click("AdminInsightsRefresh");
            await Until(() => !store.Current.SubtitleJobs.Available && Shows("Couldn’t load subtitle jobs."));
            Check(!Shows("Earlier result") && !Shows("Synthetic Series · S02E03") && store.Current.SubtitleJobs.FirstPage == null,
                "a denied history read clears the queue, outcomes and cancellation controls");

            wire.HistoryStatus = HttpStatusCode.OK;
            await Until(() => OnPage<Button>("AdminInsightsRefresh")?.IsEnabled == true);
            await Click("AdminInsightsRefresh");
            await Until(() => Shows("Synthetic Series · S02E03") && Shows("Earlier result"));
            wire.CancelStatus = HttpStatusCode.Conflict;
            var cancelId = "AdminSubtitleCancel_" + SubtitleJobsWire.JobId;
            var cancel = wire.HoldCancel = new(TaskCreationOptions.RunContinuationsAsynchronously);
            await Click(cancelId);
            await Until(() => OnPage<Button>(cancelId)?.IsEnabled == false);
            Check(wire.CancelPosts == 1 && OnPage<Button>(cancelId)?.IsEnabled == false, "a held cancel disables that job's control");
            cancel.TrySetResult();
            await Until(() => Text(notifications, "Couldn’t cancel the subtitle job."));
            Check(Text(notifications, "Couldn’t cancel the subtitle job."), "cancel failure shows the WebUI's exact message");
            wire.CancelStatus = HttpStatusCode.NoContent;
            await Click(cancelId);
            await Until(() => Shows("No results found") && indicator.CurrentView.SubtitleJobCount == 0);
            Check(wire.CancelPosts == 2 && Shows("No results found") && indicator.CurrentView.SubtitleJobCount == 0,
                "an acknowledged request reloads the real queue and updates the shared count");

            wire.Cancelled = false;
            foreach (var compact in new[] { false, true })
            {
                wire.CancelStatus = compact ? HttpStatusCode.Unauthorized : HttpStatusCode.Forbidden;
                await store.RefreshSubtitleJobsAsync();
                await Until(() => Shows("Synthetic Series · S02E03") && indicator.CurrentView.SubtitleJobCount == 12);
                var previous = Descendants(notifications).OfType<TextBlock>().ToArray();
                bool NewError() => Descendants(notifications).OfType<TextBlock>().Any(label =>
                    label.Text == "Couldn’t cancel the subtitle job." && !previous.Contains(label));
                if (compact)
                {
                    flyout.ShowAt(trigger);
                    await Until(() => flyout.IsOpen && Find<Button>(popover, cancelId) is { IsLoaded: true, IsEnabled: true });
                    Invoke(Find<Button>(popover, cancelId)!);
                }
                else await Click(cancelId);
                await Until(() => NewError() && !store.Current.SubtitleJobs.Available && !Shows("Synthetic Series · S02E03") &&
                    indicator.CurrentView.SubtitleJobCount == 0);
                Check(NewError() && store.Current.SubtitleJobs.FirstPage == null && OnPage<Button>(cancelId) == null &&
                    indicator.CurrentView.SubtitleJobCount == 0, (compact ? "Server Activity" : "Insights") +
                    " reports a denied cancellation even after access to the job is revoked");
                if (compact) { flyout.Hide(); await Until(() => !flyout.IsOpen); }
            }
            await Click("AdminInsightsTab_playback");
            Check(shell.CurrentRequest.Get("view") == null && Toggle() == null, "leaving Activity clears the subtitle view and unmounts the section");
        }
        finally
        {
            wire.HoldQueue?.TrySetResult();
            wire.HoldCancel?.TrySetResult();
            toast.Unregister();
            host.Children.Remove(frame);
            window.Content = frame;
            server.SubtitleJobs = null;
        }
    }
}
