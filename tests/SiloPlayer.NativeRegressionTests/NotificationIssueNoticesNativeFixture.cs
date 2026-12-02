using System.Net;
using System.Reflection;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using SiloPlayer.Controls;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Services;
using SiloPlayer.Helpers;
using SiloPlayer.Services;
using SiloPlayer.ViewModels;
using SiloPlayer.Views;

/// <summary>
/// Issue notices in the inbox and as toasts (official #5579, NotificationInbox.tsx and notifications.ts at bc17dc056): a reply
/// on an episode, a resolved movie, a dismissed season with a note and an untitled one. Each reads the notice subject and
/// what happened; choosing one opens its issue (or the Issues list) although it also names the episode and series.
/// Run inside the notifications-parity selector; its own file keeps it apart from that fixture's layout checks.
/// </summary>
internal static class NotificationIssueNoticesNativeFixture
{
    private const string Host = "https://notification-issues.invalid";

    internal static async Task RunAsync(StackPanel parent, Window window)
    {
        var field = typeof(SiloPlayer.App).GetField("_services", BindingFlags.NonPublic | BindingFlags.Static)!;
        var previous = (IServiceProvider)field.GetValue(null)!;
        using var wire = new Wire(); using var http = new HttpClient(wire);
        var client = new SiloApiClient(http); client.SetBaseUrl(Host); client.SetProfile("viewer");
        var api = new NotificationsApi(client); var vm = new NotificationsViewModel(api);
        using var auth = new AuthService(client, new AuthApi(client)); auth.SelectProfile("viewer");
        using var events = new EventChannelClient(client, auth);
        var toast = new ToastService(); var navigation = new NavigationService();
        var requested = new List<(Type Page, object? Parameter)>();
        using var owned = new ServiceCollection().AddSingleton(client).AddSingleton(api).AddSingleton(vm).AddSingleton(http)
            .AddTransient(_ => new NotificationSettingsViewModel(api)).AddSingleton(auth).AddSingleton(events)
            .AddSingleton(toast).AddSingleton(navigation).BuildServiceProvider();
        field.SetValue(null, new Services(owned, previous));
        var toasts = new ToastContainer(); parent.Children.Add(toasts); toast.Register(toasts, parent.DispatcherQueue);
        var frame = new Frame { Width = 1440, Height = 900 }; parent.Children.Add(frame); navigation.Frame = frame;
        navigation.NavigationRequestHandler = (type, parameter) => { requested.Add((type, parameter)); return true; };
        try
        {
            foreach (var width in new[] { 1440, 800 })
            {
                frame.Width = width; frame.Height = 900;
                window.AppWindow.ResizeClient(new Windows.Graphics.SizeInt32(width, 900)); window.AppWindow.Show(false); await Task.Delay(250);
                frame.Navigate(typeof(NotificationsPage));
                var page = (NotificationsPage)frame.Content;
                await Until(() => page.IsLoaded && vm.Notifications.Count == 4 && !vm.IsLoading && NotificationFixtureUi.Rows(page).Length == 4);
                page.UpdateLayout(); await Task.Delay(300);
                string Title(string id) => NotificationFixtureUi.Named<TextBlock>(NotificationFixtureUi.Row(page, id), "NotificationTitleText").Text;
                string Line(string id) => NotificationFixtureUi.Named<TextBlock>(NotificationFixtureUi.Row(page, id), "NotificationSubtitleText").Text;
                Require(Title("i1") == "Severance · S01E03" && Line("i1") == "Admin replied: Which player?", $"reply: {Title("i1")} | {Line("i1")}");
                Require(Title("i2") == "1917" && Line("i2") == "Your issue was resolved", $"resolved: {Title("i2")} | {Line("i2")}");
                Require(Title("i3") == "The Bear · Season 2" && Line("i3") == "Dismissed: Works here.", $"dismissed: {Title("i3")} | {Line("i3")}");
                Require(Title("i4") == "An issue you reported" && Line("i4") == "Your issue was resolved", $"untitled: {Title("i4")} | {Line("i4")}");
                Require(NotificationFixtureUi.Rows(page).All(row => ((SiloPlayer.Core.Models.Notifications.NotificationInboxEntry)row.DataContext).Notifications.Count == 1),
                    "issue notices are never grouped");
                await MediaParityNativeFixture.CaptureAsync(frame, $"notifications-issue-notices-{width}.png");

                requested.Clear();
                Invoke(NotificationFixtureUi.Link(NotificationFixtureUi.Row(page, "i1")));
                Invoke(NotificationFixtureUi.Link(NotificationFixtureUi.Row(page, "i4")));
                await Until(() => requested.Count == 2);
                Require(requested[0].Page == typeof(IssueDetailPage) && Equals(requested[0].Parameter, "rep-1"),
                    "a notice naming an episode still opens its issue: " + requested[0]);
                Require(requested[1].Page == typeof(IssuesPage), "a notice without a report opens the Issues list: " + requested[1]);
                Program.Log($"PASS: issue notices at {width}px read the subject and what happened, are never grouped, and open the issue before the episode.");
                frame.Navigate(typeof(Page)); await Task.Delay(100);
            }

            using var payload = JsonDocument.Parse(Wire.Notice("i9", "issue.reply", "Severance", 1, 3, "rep-9", "Which player?"));
            Require(NotificationToastPresenter.Show(toast, payload.RootElement), "an issue notice has a toast");
            await Until(() => NotificationFixtureUi.Descendants(toasts).OfType<TextBlock>().Any(text => text.Text.Contains("Severance · S01E03") && text.Text.Contains("Admin replied: Which player?")));
            using var untitled = JsonDocument.Parse(Wire.Notice("i8", "issue.dismissed", null, null, null, null, null));
            Require(NotificationToastPresenter.Show(toast, untitled.RootElement), "an untitled issue notice has a toast");
            await Until(() => NotificationFixtureUi.Descendants(toasts).OfType<TextBlock>().Any(text => text.Text.Contains("An issue you reported") && text.Text.Contains("Your issue was dismissed")));
            Program.Log("PASS: issue notice toasts read the subject (or An issue you reported) and what happened.");
        }
        finally
        {
            vm.CancelPendingLoad();
            await NotificationFixtureUi.DetachAsync(frame, () => { frame.Navigate(typeof(Page)); parent.Children.Remove(frame); });
            parent.Children.Remove(toasts); toast.Unregister(); navigation.Frame = null; navigation.NavigationRequestHandler = null; field.SetValue(null, previous);
        }
    }

    private static void Require(bool ok, string message) { if (!ok) throw new InvalidOperationException("Issue notices: " + message); }
    private static void Invoke(Button button) => ((IInvokeProvider)new ButtonAutomationPeer(button).GetPattern(PatternInterface.Invoke)).Invoke();
    private static async Task Until(Func<bool> ready)
    {
        for (var attempt = 0; attempt < 400; attempt++) { await Task.Delay(20); if (ready()) return; }
        throw new InvalidOperationException("Issue notices fixture did not settle.");
    }
    private sealed class Services(IServiceProvider owned, IServiceProvider previous) : IServiceProvider
    { public object? GetService(Type type) => owned.GetService(type) ?? previous.GetService(type); }

    private sealed class Wire : HttpMessageHandler
    {
        internal static string Notice(string id, string type, string? title, int? season, int? episode, string? reportId, string? note, int minutesAgo = 5)
        {
            var flags = new Dictionary<string, object?> { ["activity_id"] = "act-" + id, ["issue_id"] = "iss-" + id, ["category"] = "subtitles" };
            if (reportId != null) flags["report_id"] = reportId;
            if (title != null) flags["title"] = title;
            if (season != null) flags["season_number"] = season;
            if (episode != null) flags["episode_number"] = episode;
            if (note != null) flags["note"] = note;
            flags["target_kind"] = episode != null ? "episode" : season != null ? "season" : "movie";
            return JsonSerializer.Serialize(new
            {
                id, type, profile_id = "viewer",
                // The server also names the episode and series while the recipient can open the title.
                series_id = title == "Severance" ? "s-sev" : null, episode_id = episode != null ? "e-sev-3" : null,
                series_title = title, season_number = season, episode_number = episode,
                reason_flags = flags, created_at = (DateTimeOffset.UtcNow - TimeSpan.FromMinutes(minutesAgo)).ToString("yyyy-MM-ddTHH:mm:ss.fffZ"), read_at = (string?)null,
            });
        }

        private static HttpResponseMessage Json(string json) => new(HttpStatusCode.OK) { Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json") };

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            // Opening a notice marks it read: accept every write so the inbox shows no write error.
            if (request.Method != HttpMethod.Get) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent));
            HttpResponseMessage response = path switch
            {
                _ when path.EndsWith("/capabilities") => Json("""{"series":{"available":false},"plugin_destinations":{"available":false},"webhooks":{"available":false}}"""),
                _ when path.EndsWith("/preferences") => Json("""{"profile_id":"viewer","enabled":true,"notify_next_up":true}"""),
                _ when path.EndsWith("/unread-count") => Json("""{"count":4}"""),
                _ when path.EndsWith("/notifications") => Json("{\"items\":[" + string.Join(",",
                    Notice("i1", "issue.reply", "Severance", 1, 3, "rep-1", "Which player?", 5),
                    Notice("i2", "issue.resolved", "1917", null, null, "rep-2", null, 10),
                    Notice("i3", "issue.dismissed", "The Bear", 2, null, "rep-3", "Works here.", 15),
                    Notice("i4", "issue.resolved", null, null, null, null, null, 20)) + "],\"page\":{\"has_more\":false},\"read_cutoff\":\"fixture-cutoff\"}"),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound),
            };
            return Task.FromResult(response);
        }
    }
}
