using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Admin;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Admin;
using SiloPlayer.Core.Services.Wrapped;
using SiloPlayer.Helpers;
using SiloPlayer.Views.Admin;
using SiloPlayer.Views.WrappedStory;

/// <summary>
/// Server Wrapped (official #7124) from the real Insights page over synthetic reads: the header's button, every scene of the server's year at
/// 1440 and 460, the link to People, a failed read whose Retry reads only what failed, a refresh behind the open story, servers without
/// breakdowns, titles or viewing, and an account that stops being an administrator. Selector: server-wrapped.
/// </summary>
internal static partial class AdminMonitorShellNativeFixture
{
    private static async Task InsightsWrappedAsync(Window window, Server server, AuthService auth, NavigationService navigation)
    {
        var data = server.Insights;
        server.SessionCount = 3;
        server.RestartRequired = false;
        data.ServeCapabilities = true;
        data.Wrapped = new();
        auth.SetCurrentUser(new SiloPlayer.Core.Models.Auth.UserInfo { Id = "1", Username = "synthetic-admin", Role = "admin" });
        var frame = new Frame { Background = (Brush)Application.Current.Resources["AppBackgroundBrush"] };
        window.Content = frame;
        navigation.Frame = frame;
        T? Find<T>(DependencyObject root) where T : DependencyObject => Descendants(root).OfType<T>().FirstOrDefault();
        int Reads(string needle) { lock (data.Calls) return data.Calls.Count(call => call.Contains(needle, StringComparison.Ordinal)); }
        async Task Resize(int width)
        {
            var scale = frame.XamlRoot?.RasterizationScale ?? 1;
            window.AppWindow.ResizeClient(new Windows.Graphics.SizeInt32((int)Math.Round(width * scale), (int)Math.Round(900 * scale)));
            await Task.Delay(350);
        }
        async Task<(AdminInsightsPage Page, WrappedLauncher Button)> OpenAsync(string tab)
        {
            frame.Navigate(typeof(AdminShellPage), new AdminRouteRequest(AdminRoute.Insights, new Dictionary<string, string> { ["tab"] = tab }));
            var inner = (Frame)Field((AdminShellPage)frame.Content, "_frame")!;
            var page = (AdminInsightsPage)inner.Content;
            await Until(() => page.IsLoaded && Find<WrappedLauncher>(page) != null);
            return (page, Find<WrappedLauncher>(page)!);
        }
        static bool Says(DependencyObject root, string text) => Descendants(root).OfType<TextBlock>().Any(block => block.Text.Contains(text, StringComparison.Ordinal));
        static void Press(Button button) => ((IInvokeProvider)new ButtonAutomationPeer(button).GetPattern(PatternInterface.Invoke)).Invoke();

        const System.Reflection.BindingFlags instance = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        var wrappedApi = WrappedApi.For(SiloPlayer.App.Services.GetRequiredService<SiloApiClient>());
        WrappedInvitationPlace Invitation(AdminInsightsPage page) => (WrappedInvitationPlace)Field(Field(page, "_wrappedInvitation")!, "_place")!;

        // The fixture has a plain Window. Exercise the admin part of the quiet check with the real drawer and session sheet.
        await Resize(460);
        var (activityPage, activityLauncher) = await OpenAsync("activity");
        await Until(() => activityLauncher.Visibility == Visibility.Visible && Find<AdminActivityPage>(activityPage)?.RenderedSessionIds.Count > 0);
        var shell = (AdminShellPage)frame.Content;
        var offer = new WrappedOffer(new WrappedInvitations(wrappedApi, () => WrappedNativeFixture.Season), Invitation(activityPage).Access!, true, 2026);
        WrappedOfferStep Look() => offer.Look(typeof(AdminShellPage).GetProperty("HasOpenMonitorOverlay", instance)!.GetValue(shell) is false);
        Press((Button)((Grid)Field(shell, "_narrowLeft")!).Children[0]);
        Check(Look() == WrappedOfferStep.Wait && Look() == WrappedOfferStep.Wait, "the open drawer blocks the invitation");
        shell.TryGoBack();
        var streams = Find<AdminActivityPage>(activityPage)!;
        typeof(AdminActivityPage).GetMethod("ChooseLayout", instance)!.Invoke(streams, [AdminActivityLayout.Cards]);
        Button? Detail() => Descendants(streams).OfType<Button>().FirstOrDefault(b => AutomationProperties.GetAutomationId(b)?.StartsWith("AdminActivityCardOpen:", StringComparison.Ordinal) == true);
        await Until(() => Detail() != null);
        Press(Detail()!);
        Check(Look() == WrappedOfferStep.Wait && Look() == WrappedOfferStep.Wait, "an Activity session sheet blocks the invitation");
        typeof(AdminActivityPage).GetMethod("CloseCardDetails", instance)!.Invoke(streams, [false]);
        Check(Look() == WrappedOfferStep.Wait && Look() == WrappedOfferStep.Claim, "only two quiet looks after the sheet closes allow the claim");

        await Resize(1440);
        foreach (var (state, name) in new[] { ("no-breakdowns", "without breakdowns"), ("refused", "that does not allow it") })
        {
            data.Wrapped.Capabilities = state;
            var before = Reads("/insights/capabilities");
            var (_, hidden) = await OpenAsync("playback");
            await Until(() => Reads("/insights/capabilities") > before);
            await Task.Delay(400);
            Check(hidden.Visibility == Visibility.Collapsed, "no Server Wrapped on a server " + name);
        }
        data.Wrapped.Capabilities = "full";
        var (insights, button) = await OpenAsync("playback");
        await Until(() => button.Visibility == Visibility.Visible);
        await Task.Delay(500);
        await CaptureAsync(frame, "server-wrapped-insights-1440.png");
        Check(AutomationProperties.GetName(button) == "Server Wrapped", "the button is named Server Wrapped");

        foreach (var width in new[] { 1440, 460 })
        {
            await Resize(width);
            if (width == 460) await CaptureAsync(frame, "server-wrapped-insights-460.png");
            Press(button);
            var story = (WrappedStoryView)button.Overlay!.Content;
            await WrappedNativeFixture.SettledAsync(story);
            Check(string.Join(' ', story.Scenes.Select(scene => scene.Id)) == "time audience mix topMovies topShows peak busiest rhythm finale", $"{width}: the server's scenes in the official order ({string.Join(' ', story.Scenes.Select(scene => scene.Id))})");
            for (var index = 0; index < story.Scenes.Count; index++)
            {
                story.GoTo(index);
                await WrappedNativeFixture.SettledAsync(story);
                await CaptureAsync(story, $"server-wrapped-{width}-{index + 1:00}-{story.Scenes[index].Id}.png");
                var scroller = (ScrollViewer)story.Content;
                if (width == 1440) Check(scroller.ScrollableHeight < 1, $"{story.Scenes[index].Id} fits a 1440 by 900 window");
                foreach (var text in Descendants(story.Shown!).OfType<TextBlock>().Where(text => text.ActualWidth > 0))
                {
                    var box = text.TransformToVisual(story).TransformBounds(new(0, 0, text.ActualWidth, text.ActualHeight));
                    if (box.Left < -2 || box.Right > width + 2) Check(false, $"{width} {story.Scenes[index].Id}: \"{text.Text}\" leaves the window");
                }
            }
            button.Overlay.Close();
        }
        await Resize(1440);

        // The page's own refresh changes nothing in an open story.
        data.Calls.Clear();
        Press(button);
        var open = (WrappedStoryView)button.Overlay!.Content;
        await WrappedNativeFixture.SettledAsync(open);
        lock (data.Calls) foreach (var call in data.Calls.Where(call => call.Contains("range=custom", StringComparison.Ordinal))) Program.Log("INFO: " + call);
        var words = open.Scenes[0].Body;
        data.Wrapped.WatchSeconds += 3600 * 500;
        await (Task)typeof(AdminInsightsPage).GetMethod("RefreshAsync", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.Invoke(insights, null)!;
        Check(ReferenceEquals(words, open.Scenes[0].Body), "a refresh of the page leaves the open story as it was told");
        open.GoTo(1);
        await WrappedNativeFixture.SettledAsync(open);
        Press(Descendants(open.Shown!).OfType<Button>().Single());
        await Until(() => button.Overlay is null);
        await Task.Delay(600);
        var filters = insights.Filters;
        Check(filters.Tab == AdminInsightsTab.People && filters.Range == AdminInsightsRange.Custom && filters.FromDate == open.Year + "-01-01" && filters.ToDate == open.Year + "-12-31", $"the link opens the year in People ({filters.Tab}, {filters.FromDate} to {filters.ToDate})");
        await CaptureAsync(frame, "server-wrapped-people.png");

        // Already on the exact target route, with an applied search and another edit awaiting debounce.
        TextBox? Search() => Descendants(insights).OfType<TextBox>().FirstOrDefault(box => AutomationProperties.GetAutomationId(box) == "AdminInsightsPeopleSearch");
        Search()!.Text = "alice";
        await Until(() => Reads("search=alice") > 0);
        Check(Reads("search=alice") > 0, "the People search was applied before opening Wrapped");
        Press(button);
        var searched = (WrappedStoryView)button.Overlay!.Content;
        await WrappedNativeFixture.SettledAsync(searched);
        searched.GoTo(1);
        await WrappedNativeFixture.SettledAsync(searched);
        Search()!.Text = "pending";
        Press(Descendants(searched.Shown!).OfType<Button>().Single());
        await Until(() => button.Overlay is null && Search()?.Text == "");
        await Task.Delay(600);
        Check(Reads("search=pending") == 0 && Search()?.Text == "", "View all profiles clears the applied and pending People searches");

        // Retry reads only what failed.
        data.Wrapped.FailPeople = true;
        data.Calls.Clear();
        Press(button);
        var failed = (WrappedStoryView)button.Overlay!.Content;
        await failed.Reading;
        await Task.Delay(500);
        Check(failed.Failed && Says(failed, "Couldn\u2019t load Wrapped."), "a failed read says so");
        data.Wrapped.FailPeople = false;
        var (activity, people) = (Reads("/activity?"), Reads("/people?"));
        Press(Descendants(failed.Shown!).OfType<Button>().Single());
        await WrappedNativeFixture.SettledAsync(failed);
        Check(!failed.Failed && Reads("/activity?") == activity && Reads("/people?") == people + 1, "Retry reads people again and keeps the activity");

        // Another account role ends the story with the page.
        auth.SetCurrentUser(new SiloPlayer.Core.Models.Auth.UserInfo { Id = "1", Username = "synthetic-admin", Role = "user" });
        await Until(() => button.Overlay is null);
        Check(!WrappedOverlay.IsAnyOpen, "an account that is no administrator any more loses the story");
        auth.SetCurrentUser(new SiloPlayer.Core.Models.Auth.UserInfo { Id = "1", Username = "synthetic-admin", Role = "admin" });

        data.Wrapped.Capabilities = "no-titles";
        data.Calls.Clear();
        (insights, button) = await OpenAsync("playback");
        await Until(() => button.Visibility == Visibility.Visible);
        Press(button);
        var plain = (WrappedStoryView)button.Overlay!.Content;
        await WrappedNativeFixture.SettledAsync(plain);
        Check(!plain.Scenes.Any(scene => scene.Id is "topMovies" or "topShows") && Reads("sort=watch_time&limit=3") == 0, "a server without titles tells the year without them");
        button.Overlay.Close();
        data.Wrapped.WatchSeconds = 0;
        Press(button);
        var empty = (WrappedStoryView)button.Overlay!.Content;
        await WrappedNativeFixture.SettledAsync(empty);
        await CaptureAsync(empty, "server-wrapped-empty.png");
        Check(empty.Scenes.Count == 1 && Says(empty, "No recorded viewing for this year."), "a year without viewing says only that");
        button.Overlay.Close();

        // Both notifications queue before the UI sees either. The original lease must not revive.
        data.Wrapped.WatchSeconds = 3600;
        data.Wrapped.FailPeople = true;
        Press(button);
        var retry = (WrappedStoryView)button.Overlay!.Content;
        await Until(() => retry.Failed);
        Check(retry.Failed, "the old authority has a retry screen open");
        var previous = Invitation(insights);
        data.Wrapped.FailPeople = false;
        data.Wrapped.Capabilities = "full";
        auth.SetCurrentUser(new SiloPlayer.Core.Models.Auth.UserInfo { Id = "1", Username = "synthetic-admin", Role = "user" });
        auth.SetCurrentUser(new SiloPlayer.Core.Models.Auth.UserInfo { Id = "1", Username = "synthetic-admin", Role = "admin" });
        await Until(() => button.Overlay is null && button.Visibility == Visibility.Visible);
        Check(!WrappedOverlay.IsAnyOpen && !previous.Access!.IsCurrent, "restoring admin cannot revive an old retry or invitation");
        var current = Invitation(insights);
        var tell = await current.Story(wrappedApi, current.Access!).ReadAsync(2026, "UTC", default);
        Check(tell().Any(scene => scene.Id == "topMovies"), "the refreshed invitation uses the new titles capability");
        data.Wrapped = null;
        Program.Log("PASS: SERVER_WRAPPED_COMPLETED");
    }

    /// <summary>One invented year of the whole server.</summary>
    private sealed class InsightsWrappedState
    {
        public string Capabilities = "full";
        public long WatchSeconds = 3600L * 2814;
        public bool FailPeople;

        public string CapabilitiesBody => new JsonObject
        {
            ["allowed"] = Capabilities != "refused", ["available"] = true, ["ai_usage"] = true, ["breakdowns"] = Capabilities != "no-breakdowns", ["library"] = true, ["node_egress_daily"] = true,
            ["profile_filter"] = true, ["revision"] = "fixture", ["state"] = "available", ["titles"] = Capabilities != "no-titles", ["invitations"] = true,
        }.ToJsonString();

        public string Activity(string json)
        {
            var body = JsonNode.Parse(json)!.AsObject();
            var share = new[] { .09, .07, .1, .06, .05, .07, .04, .06, .09, .13, .12, .12 };
            var template = body["buckets"]!.AsArray().First()!.ToJsonString();
            body["bucket_unit"] = "month";
            body["buckets"] = new JsonArray([.. share.Select((part, month) =>
            {
                var bucket = JsonNode.Parse(template)!.AsObject();
                bucket["label_date"] = $"2026-{month + 1:00}-01";
                bucket["watch_seconds"] = (long)(WatchSeconds * part);
                return (JsonNode)bucket;
            })]);
            var summary = body["summary"]!.AsObject();
            summary["watch_seconds"] = WatchSeconds; summary["measured_watch_seconds"] = WatchSeconds / 2; summary["movies"] = 1284; summary["episodes"] = 6920;
            summary["peak_concurrent_streams"] = 11; summary["peak_concurrent_at"] = "2026-10-18T01:12:00.000Z";
            body["heatmap"] = new JsonArray(Cell(5, 20, 90000), Cell(2, 20, 90000), Cell(6, 21, 41000));
            return body.ToJsonString();
        }

        private static JsonObject Cell(int day, int hour, long seconds) => new() { ["day_of_week"] = day, ["hour"] = hour, ["plays"] = 40, ["watch_seconds"] = seconds };

        public static string Titles(string json)
        {
            var body = JsonNode.Parse(json)!.AsObject();
            body["sort"] = "watch_time";
            JsonArray Rows(string kind, params (string Title, int Year, long Hours, int Episodes)[] rows) => new([.. rows.Select(row => (JsonNode)new JsonObject
            {
                ["completed_plays"] = 9, ["content_id"] = row.Title, ["episodes"] = row.Episodes, ["kind"] = kind, ["last_played_at"] = null, ["plays"] = 20, ["title"] = row.Title, ["viewers"] = 5,
                ["watch_seconds"] = row.Hours * 3600, ["year"] = row.Year,
            })]);
            body["movies"] = Rows("movie", ("Glass Harbor", 1996, 64, 0), ("Everything We Forgot to Say Before the Last Train Left", 2024, 51, 0), ("Ember Ridge", 2023, 22, 0));
            body["shows"] = Rows("series", ("North Relay", 2025, 412, 52), ("Quiet Orchard", 2021, 230, 31), ("Harbor Lights", 2019, 96, 22));
            return body.ToJsonString();
        }

        public static string People(string json)
        {
            var body = JsonNode.Parse(json)!.AsObject();
            body["active_profiles"] = 23;
            body["top_profiles"] = new JsonArray([.. new[] { ("Marguerite", "marguerite.dubois", 410), ("Sam", "sam", 322), ("Living Room", "a-very-long-account-name@example.invalid", 298), ("Kids", "sam", 188), ("Noor", "noor", 120), ("Six", "six", 3) }
                .Select((row, index) => (JsonNode)new JsonObject { ["plays"] = 100 - index, ["profile_id"] = "p" + index, ["profile_name"] = row.Item1, ["user_id"] = index.ToString(), ["username"] = row.Item2, ["watch_seconds"] = row.Item3 * 3600L })]);
            return body.ToJsonString();
        }
    }
}
