using System.Net;
using System.Reflection;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using SiloPlayer;
using SiloPlayer.Controls;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Services;
using SiloPlayer.Helpers;
using SiloPlayer.Services;
using SiloPlayer.ViewModels;
using SiloPlayer.Views;
using static IssuesListNativeFixture;

/// <summary>
/// One of the viewer's issues (official #5579, pages/IssueDetail.tsx at bc17dc056) on synthetic data: skeletons, not found,
/// a failed load with Try again, an open issue with its facts, what the viewer said and the timeline, a closed one with the
/// admin's note and Reopen (and its conflict), a dismissed one, a receipt, the comment limit and a refused comment, "It's
/// fixed for me", Withdraw with its confirmation, the title link and Back, and turning reporting off. Captured at 1440 and
/// 800 wide and at Extra Large text, with bounds checks for clipped text and for the scrollbar.
/// </summary>
internal static class IssueDetailNativeFixture
{
    private const string Host = "https://issue-detail.invalid";

    internal static async Task RunAsync(StackPanel parent, Window window)
    {
        var field = typeof(App).GetField("_services", BindingFlags.NonPublic | BindingFlags.Static)!;
        var previous = (IServiceProvider)field.GetValue(null)!;
        using var wire = new DetailWire(); using var http = new HttpClient(wire);
        var client = new SiloApiClient(http); client.SetBaseUrl(Host); client.SetProfile("viewer");
        using var auth = new AuthService(client, new AuthApi(client)); auth.SelectProfile("viewer");
        var api = new IssuesApi(client);
        using var store = new IssueStatusStore(api, client, auth);
        var settings = new SettingsService(Path.Combine(Program.ResultDirectory, "issue-detail-settings"));
        var prefs = settings.Load(); prefs.UiTextScale = "default"; settings.Save(prefs);
        var accessibility = new AccessibilityService(settings, new ThemeService(settings, new SettingsApi(client)));
        var navigation = new NavigationService();
        var toast = new ToastService();
        var requested = new List<(Type Page, object? Parameter)>();
        using var owned = new ServiceCollection().AddSingleton(client).AddSingleton(api).AddSingleton(store).AddSingleton(auth)
            .AddSingleton(settings).AddSingleton(accessibility).AddSingleton(navigation).AddSingleton(toast)
            .AddTransient(_ => new IssuesListViewModel(api)).BuildServiceProvider();
        field.SetValue(null, new Services(owned, previous));
        var toasts = new ToastContainer(); parent.Children.Add(toasts); toast.Register(toasts, parent.DispatcherQueue);
        var frame = new Frame { Width = 1440, Height = 900 }; parent.Children.Add(frame);
        navigation.Frame = frame;
        navigation.NavigationRequestHandler = (type, parameter) => { requested.Add((type, parameter)); return true; };
        try
        {
            foreach (var width in new[] { 1440, 800 })
            {
                await Resize(frame, window, width);
                store.Reset(); wire.Reset();

                // --- skeletons, then the open issue ----------------------------------------------------------------
                wire.Hold = new();
                var page = await Open(frame, "open-1");
                await Until(() => Visible(page, "LoadingPanel"));
                Require(Visible(page, "BackButton") && Text(page, "BackButton") == "All issues", "Back reads All issues");
                await Capture(frame, $"issue-detail-loading-{width}.png");
                wire.Hold.SetResult();
                await Until(() => Visible(page, "ReportPanel"));
                await Task.Delay(200);
                Require(((TextBlock)page.FindName("TitleLinkText")).Text == "Severance" && Visible(page, "TitleLink") && !Visible(page, "TitlePlain"), "the title links to its page");
                Require(Text(page, "DetailText") == "S01E03 · In Perpetuity" && Text(page, "CategoryText") == "Subtitles", "detail and category");
                Require(BadgeText(page) == "Open", "status badge");
                var facts = Facts(page);
                Require(facts.SequenceEqual(new[] { "Version: Director's Cut · 2160p HDR · HEVC", "Timestamp: 12:34", "Reported: Nov 29, 2026", "Last update: Nov 29, 2026" }),
                    "facts: " + string.Join(" | ", facts));
                Require(Visible(page, "DescriptionSection") && Text(page, "DescriptionText") == "Subtitles drift after the opening.\nWorse after the intro." && Visible(page, "PlaybackText"), "what you said keeps its line break");
                Require(!Visible(page, "AdminNoteCard") && !Visible(page, "ReopenCard"), "an open issue has no note or Reopen");
                var timeline = Timeline(page);
                Require(timeline.Length == 3 && timeline[0].StartsWith("You · Nov 29, 2026, ") && timeline[0].EndsWith("| Reopened") &&
                        timeline[1].StartsWith("Mark · ") && timeline[1].EndsWith("| Looking into it.\nWhich player?") && timeline[2].StartsWith("Server · ") && timeline[2].EndsWith("| Status changed to triaged"),
                    "timeline: " + string.Join(" || ", timeline));
                Require(Visible(page, "CommentForm") && Visible(page, "FixedAction") && Visible(page, "WithdrawAction"), "the open issue's actions");
                Require(((TextBox)page.FindName("CommentBox")).PlaceholderText == "Only you and the admins see comments" && !((Button)page.FindName("SendCommentButton")).IsEnabled, "comment box and disabled Send");
                Require(ReferenceEquals(AutomationProperties.GetLabeledBy((TextBox)page.FindName("CommentBox")), page.FindName("CommentLabel")), "the comment box is labelled Add a comment");
                RequireUnclipped(page, width, "open issue");
                await RequireScroller(frame, page, width);
                await Capture(frame, $"issue-detail-open-{width}.png");

                // --- comment: the limit, a refusal, then a comment that clears the box --------------------------------
                var box = (TextBox)page.FindName("CommentBox"); var send = (Button)page.FindName("SendCommentButton");
                box.Text = new string('a', 2001);
                await Until(() => Visible(page, "CommentTooLongText"));
                Require(Visible(page, "CommentTooLongText") && Text(page, "CommentTooLongText") == "Keep it under 2000 characters." && !send.IsEnabled, "over 2000 characters");
                await ScrollToEnd(page);
                await Capture(frame, $"issue-detail-comment-too-long-{width}.png");
                box.Text = "Still happens on the TV.";
                await Until(() => !Visible(page, "CommentTooLongText") && send.IsEnabled);
                Require(!Visible(page, "CommentTooLongText") && send.IsEnabled, "a comment within the limit can be sent");
                wire.CommentRefused = true;
                Invoke(send);
                await Until(() => ToastText(toasts).Contains("This issue has too many comments."));
                Require(box.Text == "Still happens on the TV.", "a refused comment keeps its text");
                wire.CommentRefused = false; await Task.Delay(300);
                Invoke(send);
                await Until(() => box.Text.Length == 0 && wire.Comments.Count == 2);
                Require(wire.Comments.Last() == "{\"body\":\"Still happens on the TV.\"}", "comment body: " + wire.Comments.Last());
                Program.Log($"PASS: issue detail at {width}px: skeletons, the open issue, the comment limit, a refused comment, a sent comment.");

                // --- It's fixed for me --------------------------------------------------------------------------------
                Invoke((Button)page.FindName("FixedButton"));
                await Until(() => ToastText(toasts).Contains("Thanks. We let the admins know.") && wire.Resolves == 1);
                await Until(() => Visible(page, "ReopenCard"));
                Program.Log($"PASS: issue detail at {width}px: It's fixed for me thanks the viewer and the page shows the resolved issue.");

                // --- a report whose comments also go to the issue tracker (official #5828) --------------------------------
                Require(!Visible(page, "CommentSharedText"), "an unshared report keeps the placeholder and has no tracker note");
                page = await Open(frame, "shared-1");
                await Until(() => Visible(page, "ReportPanel")); await Task.Delay(200);
                var sharedBox = (TextBox)page.FindName("CommentBox");
                Require(Visible(page, "CommentSharedText") && Text(page, "CommentSharedText") == "Comments also go to the issue tracker your server's administrators use.", "the tracker note: " + Text(page, "CommentSharedText"));
                Require(sharedBox.PlaceholderText == "", "the 'only you and the admins' placeholder is gone: " + sharedBox.PlaceholderText);
                RequireUnclipped(page, width, "shared report");
                await ScrollToEnd(page);
                await Capture(frame, $"issue-detail-shared-comments-{width}.png");
                sharedBox.Text = "Shared with the tracker.";
                var sharedSend = (Button)page.FindName("SendCommentButton");
                await Until(() => sharedSend.IsEnabled);
                wire.Comments.Clear();
                Invoke(sharedSend);
                await Until(() => wire.Comments.Count == 1 && sharedBox.Text.Length == 0);
                Require(wire.Comments[0] == "{\"body\":\"Shared with the tracker.\",\"tracker_disclosure_shown\":true}", "a shared comment says the viewer was told: " + wire.Comments[0]);
                Program.Log($"PASS: issue detail at {width}px: a shared report's comment form says comments go to the tracker, and its comment carries tracker_disclosure_shown.");

                // --- closed with a note: Reopen, then a Reopen another issue covers --------------------------------------
                page = await Open(frame, "closed-1");
                await Until(() => Visible(page, "ReportPanel"));
                await Task.Delay(150);
                Require(BadgeText(page) == "Resolved" && Text(page, "AdminNoteText") == "Replaced the file." && Visible(page, "ReopenCard") && !Visible(page, "FixedAction"), "the closed issue");
                Require(Facts(page).Contains("Resolved: Nov 21, 2026") && !Facts(page).Any(fact => fact.StartsWith("Timestamp")), "closed facts: " + string.Join(" | ", Facts(page)));
                Require(Visible(page, "PlaybackOnlyText") && !Visible(page, "DescriptionSection"), "playback attached without a description");
                RequireUnclipped(page, width, "closed issue");
                await Capture(frame, $"issue-detail-closed-{width}.png");
                Invoke((Button)page.FindName("ReopenButton"));
                await Until(() => ToastText(toasts).Contains("Issue reopened"));
                wire.ReopenConflict = true;
                await Until(() => Visible(page, "ReopenCard") && ((Button)page.FindName("ReopenButton")).IsEnabled);
                Invoke((Button)page.FindName("ReopenButton"));
                await Until(() => ToastText(toasts).Contains("Another open issue already covers this."));
                wire.ReopenConflict = false;
                Program.Log($"PASS: issue detail at {width}px: the admin note, Reopen, and a Reopen another issue already covers.");

                // --- dismissed and the receipt -----------------------------------------------------------------------
                page = await Open(frame, "dismissed-1");
                await Until(() => Visible(page, "ReportPanel")); await Task.Delay(150);
                Require(BadgeText(page) == "Dismissed" && Facts(page).Contains("Dismissed: Nov 21, 2026") && !Facts(page).Any(fact => fact.StartsWith("Version")) &&
                    Text(page, "DetailText") == "Season 2" && Visible(page, "TitlePlain") && !Visible(page, "TitleLink"), "dismissed season: " + string.Join(" | ", Facts(page)));
                page = await Open(frame, "receipt-1");
                await Until(() => Visible(page, "ReportPanel")); await Task.Delay(150);
                Require(Visible(page, "ReceiptTitle") && Visible(page, "ReceiptDetail") && !Visible(page, "TitleLink") && !Visible(page, "TitlePlain") && !Visible(page, "DetailText"), "receipt header");
                Require(!Visible(page, "CommentForm") && !Visible(page, "ReopenCard") && !Visible(page, "TimelineSection") && !Visible(page, "FixedAction") && Visible(page, "WithdrawAction"), "a receipt only withdraws");
                Require(Facts(page).SequenceEqual(new[] { "Reported: Nov 18, 2026", "Last update: Nov 19, 2026", "Resolved: Nov 19, 2026" }), "receipt facts: " + string.Join(" | ", Facts(page)));
                RequireUnclipped(page, width, "receipt");
                await Capture(frame, $"issue-detail-receipt-{width}.png");
                Program.Log($"PASS: issue detail at {width}px: a dismissed season and a receipt.");

                // --- not found, a failed load with Try again --------------------------------------------------------------
                page = await Open(frame, "gone");
                await Until(() => Visible(page, "ErrorCard"));
                Require(Text(page, "ErrorText") == "This issue doesn't exist or was withdrawn." && !Visible(page, "RetryButton"), "not found has no retry");
                await Capture(frame, $"issue-detail-not-found-{width}.png");
                wire.FlakyFails = true;
                page = await Open(frame, "flaky");
                await Until(() => Visible(page, "ErrorCard"), seconds: 12);
                Require(Text(page, "ErrorText") == "Couldn't load this issue." && Visible(page, "RetryButton"), "a failed load offers Try again");
                await Capture(frame, $"issue-detail-load-failed-{width}.png");
                wire.FlakyFails = false;
                Invoke((Button)page.FindName("RetryButton"));
                await Until(() => Visible(page, "ReportPanel"));
                Program.Log($"PASS: issue detail at {width}px: not found without a retry, a failed load with Try again.");

                // --- title link, Back, Withdraw ------------------------------------------------------------------------
                page = await Open(frame, "open-1");
                await Until(() => Visible(page, "ReportPanel"));
                requested.Clear();
                ((IInvokeProvider)new Microsoft.UI.Xaml.Automation.Peers.HyperlinkButtonAutomationPeer((HyperlinkButton)page.FindName("TitleLink"))
                    .GetPattern(Microsoft.UI.Xaml.Automation.Peers.PatternInterface.Invoke)).Invoke();
                Invoke((Button)page.FindName("BackButton"));
                await Until(() => requested.Count == 2);
                Require(requested[0].Page == typeof(ItemDetailPage) && Equals(requested[0].Parameter, "ep-3") && requested[1].Page == typeof(IssuesPage), "title link and Back: " + string.Join(", ", requested));
                requested.Clear();
                Invoke((Button)page.FindName("WithdrawButton"));
                ContentDialog? dialog = null;
                await Until(() => NativeDialogs.IsRealized(dialog = FindDialog(window)));
                Require((string)dialog!.Title == "Withdraw this issue?" && (string)dialog.Content == "Your issue and comments will be deleted." &&
                    dialog.PrimaryButtonText == "Withdraw issue" && dialog.CloseButtonText == "Cancel", "withdraw confirmation");
                await Task.Delay(300);
                // The dialog draws in the popup layer, which a capture of the page leaves out.
                try { await Capture(dialog, $"issue-detail-withdraw-confirm-{width}.png"); }
                catch (Exception error) { Program.Log("Withdraw dialog capture unavailable: " + error.Message); }
                Invoke(Descendants(dialog).OfType<Button>().First(button => button.Name == "PrimaryButton"));
                await Until(() => ToastText(toasts).Contains("Issue withdrawn") && requested.Any(entry => entry.Page == typeof(IssuesPage)));
                Require(wire.Withdrawals == 1, "one DELETE");
                Program.Log($"PASS: issue detail at {width}px: the title link, Back, and Withdraw with its confirmation.");

                // --- Extra Large text --------------------------------------------------------------------------------
                prefs = settings.Load(); prefs.UiTextScale = "x-large"; settings.Save(prefs);
                // As the shell does: one pass right after navigation, before the issue arrives.
                page = await Open(frame, "open-1"); accessibility.ApplySaved(page);
                await Until(() => Visible(page, "ReportPanel")); await Task.Delay(150);
                page.UpdateLayout(); await Task.Delay(300);
                Require(((TextBlock)page.FindName("DescriptionText")).FontSize >= 17.4, "Extra Large text scales the page");
                RequireScaledOnce(page, "BackButton"); RequireScaledOnce(page, "WithdrawButton");
                RequireUnclipped(page, width, "extra large");
                await RequireScroller(frame, page, width);
                await Capture(frame, $"issue-detail-xl-{width}.png");
                page = await Open(frame, "closed-1"); accessibility.ApplySaved(page);
                await Until(() => Visible(page, "ReportPanel")); await Task.Delay(150);
                page.UpdateLayout(); await Task.Delay(300);
                RequireScaledOnce(page, "ReopenButton");
                RequireUnclipped(page, width, "extra large closed");
                await Capture(frame, $"issue-detail-closed-xl-{width}.png");
                prefs = settings.Load(); prefs.UiTextScale = "default"; settings.Save(prefs);
                Program.Log($"PASS: issue detail at {width}px with Extra Large text: nothing clipped.");

                // --- reporting turned off while the issue is open ----------------------------------------------------
                page = await Open(frame, "open-1");
                await Until(() => Visible(page, "ReportPanel"));
                requested.Clear(); wire.StatusDenied = true;
                await store.GetFreshAsync();
                await Until(() => requested.Any(entry => entry.Page == typeof(HomePage)));
                wire.StatusDenied = false;
                Program.Log($"PASS: issue detail at {width}px: turning reporting off takes the page Home.");
                frame.Navigate(typeof(Page)); await Task.Delay(100);
            }
        }
        finally
        {
            await NotificationFixtureUi.DetachAsync(frame, () => { frame.Navigate(typeof(Page)); parent.Children.Remove(frame); });
            parent.Children.Remove(toasts); toast.Unregister(); navigation.Frame = null; navigation.NavigationRequestHandler = null; field.SetValue(null, previous);
        }
    }

    /// <summary>A button's text at Extra Large is 14 x 1.25, not scaled a second time once its template appeared.</summary>
    private static void RequireScaledOnce(IssueDetailPage page, string name)
    {
        var sizes = Descendants((DependencyObject)page.FindName(name)).OfType<TextBlock>().Select(text => text.FontSize).ToArray();
        Require(sizes.Length > 0 && sizes.All(size => Math.Abs(size - 17.5) < 0.1), $"{name} text is scaled once to 17.5: {string.Join(", ", sizes)}");
    }

    private static async Task<IssueDetailPage> Open(Frame frame, string id)
    {
        frame.Navigate(typeof(Page)); await Task.Delay(60);
        frame.Navigate(typeof(IssueDetailPage), id);
        var page = (IssueDetailPage)frame.Content;
        await Until(() => page.IsLoaded);
        return page;
    }

    private static string BadgeText(IssueDetailPage page) => ((TextBlock)((Border)((ContentPresenter)page.FindName("BadgeHost")).Content).Child).Text;

    private static string[] Facts(IssueDetailPage page) => ((Grid)page.FindName("FactsGrid")).Children.OfType<StackPanel>()
        .Select(fact => string.Join(": ", fact.Children.OfType<TextBlock>().Select(text => text.Text))).ToArray();

    private static string[] Timeline(IssueDetailPage page) => ((StackPanel)page.FindName("TimelineHost")).Children.OfType<StackPanel>()
        .Select(item => string.Join(" | ", item.Children.OfType<TextBlock>().Select(text => text.Inlines.Count > 0
            ? string.Concat(text.Inlines.OfType<Microsoft.UI.Xaml.Documents.Run>().Select(run => run.Text)) : Lines(text.Text)))).ToArray();

    private static string ToastText(ToastContainer toasts) => string.Join("\n", Descendants(toasts).OfType<TextBlock>().Select(text => text.Text));

    private static bool Shown(FrameworkElement element, FrameworkElement root)
    {
        for (DependencyObject? node = element; node != null && !ReferenceEquals(node, root); node = VisualTreeHelper.GetParent(node))
            if (node is UIElement { Visibility: Visibility.Collapsed }) return false;
        return true;
    }

    private static bool Visible(Page page, string name) => page.FindName(name) is FrameworkElement element && Shown(element, page) && element.ActualHeight > 0;

    private static string Lines(string text) => text.Replace("\r\n", "\n").Replace('\r', '\n');

    private static string Text(Page page, string name) => page.FindName(name) switch
    {
        TextBlock text => Lines(text.Text),
        Button { Content: StackPanel panel } => string.Join("", panel.Children.OfType<TextBlock>().Select(text => text.Text)),
        _ => "",
    };

    private static async Task ScrollToEnd(IssueDetailPage page)
    {
        var scroller = (ScrollViewer)page.FindName("PageScroller");
        scroller.ChangeView(null, scroller.ScrollableHeight, null, true); await Task.Delay(200);
    }

    /// <summary>No text is cut and every shown text ends inside the column, short of the scrollbar's gutter.</summary>
    private static void RequireUnclipped(IssueDetailPage page, int width, string where)
    {
        var gutter = width >= 640 ? 24d : 16d;
        foreach (var text in Descendants(page).OfType<TextBlock>().Where(text => Shown(text, page) && text.ActualWidth > 0 && text.Text.Length > 0))
        {
            var bounds = text.TransformToVisual(page).TransformBounds(new Windows.Foundation.Rect(0, 0, text.ActualWidth, text.ActualHeight));
            Require(bounds.Right <= page.ActualWidth - gutter + 1, $"{where}: \"{text.Text}\" ends at {bounds.Right:0} past the column ({page.ActualWidth - gutter:0})");
            if (text.TextTrimming != TextTrimming.None) continue;
            if (text.TextWrapping != TextWrapping.NoWrap)
            {
                // Wrapping text: the height layout gave it holds every line it asked for at its width. (A detached probe
                // measures without the inherited theme font and misreads lines, w04-a.)
                var wanted = text.DesiredSize.Height - text.Margin.Top - text.Margin.Bottom;
                Require(text.ActualHeight + 1.5 >= wanted, $"{where}: \"{text.Text}\" is cut: {text.ActualHeight:0} of {wanted:0} high");
                continue;
            }
            var probe = new TextBlock { Text = text.Text, FontSize = text.FontSize, FontWeight = text.FontWeight, FontFamily = text.FontFamily, LineHeight = text.LineHeight, LineStackingStrategy = text.LineStackingStrategy };
            probe.Measure(new Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity));
            Require(text.ActualWidth + 1.5 >= probe.DesiredSize.Width, $"{where}: \"{text.Text}\" is cut: {text.ActualWidth:0} of {probe.DesiredSize.Width:0} wide");
        }
    }

    /// <summary>The scroller spans the page; the column keeps max-w-3xl and its gutters; the expanded scrollbar sits past it.</summary>
    private static async Task RequireScroller(Frame frame, IssueDetailPage page, int width)
    {
        // A short window makes any issue scroll; the expanded bar must still clear the column.
        frame.Height = 480; page.UpdateLayout(); await Task.Delay(200);
        try
        {
        var scroller = (ScrollViewer)page.FindName("PageScroller"); var column = (FrameworkElement)page.FindName("Column");
        var gutter = width >= 640 ? 24d : 16d; var expected = Math.Min(page.ActualWidth, 768d) - 2 * gutter;
        var left = column.TransformToVisual(page).TransformPoint(new()).X;
        Require(Math.Abs(scroller.ActualWidth - page.ActualWidth) < 1, $"the issue scroller spans the page: {scroller.ActualWidth} of {page.ActualWidth}");
        Require(Math.Abs(column.ActualWidth - expected) < 1 && Math.Abs(left - (page.ActualWidth - expected) / 2) < 1, $"the column keeps max-w-3xl and its gutters: left {left:0}, width {column.ActualWidth:0}");
        var right = left + column.ActualWidth;
        Require(scroller.ScrollableHeight > 0, "the issue page scrolls");
        VisualStateManager.GoToState(scroller, "MouseIndicator", false); await Task.Delay(250);
        // The page scroller's own bar, not one inside the comment box.
        var bar = Descendants(scroller).OfType<ScrollBar>().First(candidate => candidate.Orientation == Orientation.Vertical && OwnScroller(candidate) == scroller);
        bar.UpdateLayout();
        var barLeft = bar.TransformToVisual(page).TransformPoint(new()).X;
        Require(bar.ActualWidth > 0 && barLeft >= right - 1 && barLeft + bar.ActualWidth <= page.ActualWidth + 1,
            $"the scrollbar ({barLeft:0}..{barLeft + bar.ActualWidth:0}) sits between the column ({right:0}) and the window edge ({page.ActualWidth:0})");
        Program.Log($"Issue scroller {scroller.ActualWidth:0} wide, column ends at {right:0}, scrollbar at {barLeft:0}.");
        }
        finally { frame.Height = 900; page.UpdateLayout(); await Task.Delay(150); }
    }

    private static ScrollViewer? OwnScroller(DependencyObject element)
    {
        for (var node = VisualTreeHelper.GetParent(element); node != null; node = VisualTreeHelper.GetParent(node))
            if (node is ScrollViewer viewer) return viewer;
        return null;
    }

    private static ContentDialog? FindDialog(Window window) => window.Content?.XamlRoot is { } root
        ? VisualTreeHelper.GetOpenPopupsForXamlRoot(root).Where(popup => popup.Child != null).SelectMany(popup => Descendants(popup.Child!).Prepend(popup.Child!)).OfType<ContentDialog>().FirstOrDefault() : null;

    private sealed class Services(IServiceProvider owned, IServiceProvider previous) : IServiceProvider
    { public object? GetService(Type type) => owned.GetService(type) ?? previous.GetService(type); }

    private sealed class DetailWire : HttpMessageHandler
    {
        internal TaskCompletionSource? Hold;
        internal bool CommentRefused, ReopenConflict, FlakyFails, StatusDenied;
        internal int Resolves, Withdrawals;
        internal readonly List<string> Comments = [];

        internal void Reset() { Hold = null; CommentRefused = ReopenConflict = FlakyFails = StatusDenied = false; Resolves = Withdrawals = 0; Comments.Clear(); }

        private static HttpResponseMessage Json(object value, HttpStatusCode status = HttpStatusCode.OK)
            => new(status) { Content = new StringContent(JsonSerializer.Serialize(value), System.Text.Encoding.UTF8, "application/json") };
        private static HttpResponseMessage Problem(HttpStatusCode status, string type, string detail) => new(status)
        {
            Content = new StringContent(JsonSerializer.Serialize(new { type = "https://silo.invalid/docs/api/v2/problems/" + type, status = (int)status, detail }),
                System.Text.Encoding.UTF8, "application/problem+json"),
        };

        private static object Activity(string id, string kind, string author, string? name, string body, string? to, string at) => new
        {
            id, kind, author, author_name = name, body, status_to = to, created_at = at,
        };

        private static object Report(string id, string status = "open") => id switch
        {
            "closed-1" => new
            {
                id, issue_id = "i-" + id, status, category = "video", receipt = false,
                target = new { kind = "movie", content_id = "m-1917", title = "1917", year = 2019 }, version = (object?)null,
                description = "", playback_attached = true, resolution_note = "Replaced the file.",
                created_at = "2026-11-20T12:00:00Z", updated_at = "2026-11-21T12:00:00Z", resolved_at = status == "open" ? null : "2026-11-21T12:00:00Z",
                activity = new[] { Activity("c1", "status", "admin", "Mark", "Replaced the file.", "resolved", "2026-11-21T12:00:00Z") },
            },
            "dismissed-1" => new
            {
                id, issue_id = "i-" + id, status = "dismissed", category = "audio", receipt = false,
                target = new { kind = "season", content_id = "", series_id = "bear", season_number = 2, title = "The Bear" }, version = (object?)null,
                description = "Dialogue is quiet.", playback_attached = false, resolution_note = "Works here.",
                created_at = "2026-11-20T12:00:00Z", updated_at = "2026-11-21T12:00:00Z", resolved_at = "2026-11-21T12:00:00Z",
                activity = Array.Empty<object>(),
            },
            "receipt-1" => new
            {
                id, issue_id = "i-" + id, status = "resolved", category = "metadata", receipt = true,
                target = new { kind = "movie", content_id = "" }, version = (object?)null, description = "", playback_attached = false,
                created_at = "2026-11-18T12:00:00Z", updated_at = "2026-11-19T12:00:00Z", resolved_at = "2026-11-19T12:00:00Z",
            },
            _ => (object)new
            {
                id, issue_id = "i-" + id, status, category = "subtitles", receipt = false,
                target = new { kind = "episode", content_id = "ep-3", series_id = "sev", season_number = 1, episode_number = 3, title = "Severance", episode_title = "In Perpetuity" },
                version = new { file_id = "f-77", label = "Director's Cut · 2160p HDR · HEVC", hdr = true, resolution = "2160p" },
                description = "Subtitles drift after the opening.\nWorse after the intro.", position_ms = 754000, playback_attached = true,
                created_at = "2026-11-29T12:00:00Z", updated_at = "2026-11-29T14:00:00Z", resolved_at = status == "open" ? null : "2026-11-29T15:00:00Z",
                resolution_note = status == "open" ? null : "Thanks for checking.",
                activity = new[]
                {
                    Activity("a1", "status", "you", null, "", "open", "2026-11-29T12:00:00Z"),
                    Activity("a2", "comment", "admin", "Mark", "Looking into it.\nWhich player?", null, "2026-11-29T13:00:00Z"),
                    Activity("a3", "status", "system", null, "", "triaged", "2026-11-29T14:00:00Z"),
                },
            },
        };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/api/v2/issues/status")
                return Json(new { allowed = !StatusDenied, categories = new[] { "video", "audio", "subtitles", "metadata", "version", "other" }, comments_supported = true,
                    revision = StatusDenied ? "r-off" : "r-on", shared_with_tracker = false, state = "available" });
            if (!path.StartsWith("/api/v2/issues/", StringComparison.Ordinal)) return new HttpResponseMessage(HttpStatusCode.NotFound);
            var parts = path["/api/v2/issues/".Length..].Split('/');
            var id = Uri.UnescapeDataString(parts[0]);
            if (request.Method == HttpMethod.Get)
            {
                if (Hold is { } hold) { await hold.Task.WaitAsync(ct); Hold = null; }
                if (id == "gone") return Problem(HttpStatusCode.NotFound, "not_found", "Issue report not found.");
                if (id == "flaky" && FlakyFails) return Problem(HttpStatusCode.InternalServerError, "internal", "boom");
                if (id == "shared-1")
                {
                    var shared = JsonSerializer.SerializeToNode(Report(id, "open"))!.AsObject();
                    shared["comments_shared_with_tracker"] = true;
                    return Json(shared);
                }
                return Json(id == "closed-1" ? Report(id, "resolved") : Report(id, Resolves > 0 && id == "open-1" ? "resolved" : "open"));
            }
            if (request.Method == HttpMethod.Delete) { Withdrawals++; return new HttpResponseMessage(HttpStatusCode.NoContent); }
            switch (parts.ElementAtOrDefault(1))
            {
                case "comments":
                    Comments.Add(await request.Content!.ReadAsStringAsync(ct));
                    return CommentRefused ? Problem(HttpStatusCode.TooManyRequests, "rate_limited", "This issue has too many comments.")
                        : Json(new { id = "a9", kind = "comment", author = "you", body = "Still happens on the TV.", created_at = "2026-11-30T09:00:00Z" }, HttpStatusCode.Created);
                case "resolve":
                    Resolves++;
                    return Json(Report(id, "resolved"));
                case "reopen":
                    return ReopenConflict ? Problem(HttpStatusCode.Conflict, "conflict", "Another open report already covers this.") : Json(Report(id, "open"));
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }
    }
}
