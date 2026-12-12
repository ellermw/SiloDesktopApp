using System.Net;
using System.Reflection;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Services;
using SiloPlayer.Services;
using SiloPlayer.ViewModels;
using SiloPlayer.Views;
using Windows.Graphics.Imaging;
using Windows.Storage;

/// <summary>
/// Official #5382 on the real Settings page: the third Emby mode, Server URL. Shown only when the server's import capability says
/// emby_custom_server, falls back to Connect when that goes away, sends emby_base_url with the trimmed address and name and the password
/// as typed, scopes its start error to the form, and clears the password after a started run. Dispatch: SILO_NATIVE_TEST_ONLY=history-import-emby-url.
/// </summary>
internal static class HistoryImportEmbyUrlNativeFixture
{
    internal static async Task RunAsync(StackPanel parent)
    {
        var handler = new ImportHandler();
        using var http = new HttpClient(handler);
        var client = new SiloApiClient(http);
        client.SetBaseUrl("https://emby-url-fixture.invalid");
        var auth = new AuthService(client, new AuthApi(client));
        auth.SetTokens("fixture-token", "fixture-refresh", 86400);
        auth.SetCurrentUser(new() { Id = "42", Role = "user" });
        auth.SelectProfile("primary-fixture", profile: new() { Id = "primary-fixture", Name = "Primary", IsPrimary = true });
        var settings = new SettingsService(Path.Combine(Program.ResultDirectory, "emby-url-settings"));
        var api = new SettingsApi(client);
        var theme = new ThemeService(settings, api);
        var vm = new SettingsViewModel(api, new CatalogApi(client), new AuthApi(client), new HistoryImportApi(client), new WatchProvidersApi(client),
            auth, theme, settings, new AccessibilityService(settings, theme));
        using var services = new ServiceCollection()
            .AddSingleton(client).AddSingleton(api).AddSingleton(settings).AddSingleton(theme).AddSingleton(vm)
            .AddSingleton(new CatalogApi(client)).AddSingleton(new AuthApi(client)).AddSingleton(new RequestsApi(client)).AddSingleton(auth)
            .AddSingleton(new CardOverlayService(api)).AddSingleton(new UICustomizationService(api)).AddSingleton(new ToastService())
            .AddSingleton(new AccessibilityService(settings, theme))
            .BuildServiceProvider();
        var field = typeof(SiloPlayer.App).GetField("_services", BindingFlags.NonPublic | BindingFlags.Static)!;
        var previous = field.GetValue(null);
        field.SetValue(null, services);
        var page = new SettingsPage { Width = 1440, Height = 1500 };
        parent.Children.Add(page);
        try
        {
            await Task.Delay(100);
            Invoke(page, "BuildSettingsOverview");
            Invoke(page, "ShowSettingsDetail", (Button)page.FindName("ImportTab"));
            vm.ImportProfileId = "primary-fixture";

            // An older server (no emby_custom_server member): Connect and Saved only.
            handler.Capability = """{"state":"available","allowed":true,"revision":2,"plex_connection_fallback":true,"max_plex_connections":8}""";
            await Reload(vm);
            Invoke(page, "UpdateImportPanelVisibility");
            var direct = (Button)page.FindName("ImportEmbyDirectModeBtn");
            Check(direct.Visibility == Visibility.Collapsed && !vm.SupportsEmbyDirect, "a server without emby_custom_server does not offer Server URL");

            // A server that supports it: the third mode appears between Connect and Saved.
            handler.Capability = """{"state":"available","allowed":true,"revision":3,"plex_connection_fallback":true,"max_plex_connections":8,"emby_custom_server":true}""";
            await Reload(vm);
            Invoke(page, "UpdateImportPanelVisibility");
            Check(direct.Visibility == Visibility.Visible && vm.SupportsEmbyDirect, "a server that supports it offers Server URL");
            var selector = (StackPanel)page.FindName("ImportEmbyModeSelector");
            Check(selector.Children.OfType<Button>().Select(button => button.Name).SequenceEqual(["ImportEmbyConnectModeBtn", "ImportEmbyDirectModeBtn", "ImportEmbySavedModeBtn"]),
                "the modes are Connect, Server URL, Saved in that order");
            Check(vm.ImportEmbyMode == "connect", "Connect stays the default mode");
            Check(((Button)page.FindName("ImportEmbyConnectModeBtn")).Content?.ToString() == "Emby Connect" && direct.Content?.ToString() == "Server URL"
                && ((Button)page.FindName("ImportEmbySavedModeBtn")).Content?.ToString() == "Saved Server", "the mode labels read Emby Connect, Server URL and Saved Server");

            Invoke(page, "ImportEmbyMode_Click", direct, new RoutedEventArgs());
            var panel = (FrameworkElement)page.FindName("ImportEmbyDirectPanel");
            var url = (TextBox)page.FindName("EmbyServerUrlBox");
            var user = (TextBox)page.FindName("EmbyDirectUsernameBox");
            var password = (PasswordBox)page.FindName("EmbyDirectPasswordBox");
            var start = (Button)page.FindName("StartImportButton");
            Check(panel.Visibility == Visibility.Visible && ((FrameworkElement)page.FindName("ImportEmbyConnectPanel")).Visibility == Visibility.Collapsed, "Server URL shows its own form");
            Check(url.PlaceholderText == "https://emby.example.com", "the address field shows the example address");
            Check(password.PlaceholderText == "Leave blank if the account has none", "the password field says it may be left blank");
            var texts = Descendants(panel).OfType<TextBlock>().Select(text => text.Text).ToArray();
            Check(texts.Contains("Emby Server URL") && texts.Contains("Emby Username") && texts.Contains("Emby Password")
                && texts.Contains("Enter the base URL for the Emby server you want to import from."), "the form uses the official labels and help text");
            // Official #5367: every History Import field is labelled by the text shown beside it.
            foreach (var (labelledField, label) in new[]
            {
                ("EmbyConnectUsernameBox", "Email or Username"), ("EmbyConnectPasswordBox", "Password"), ("EmbyConnectServerCombo", "Server"),
                ("EmbyServerUrlBox", "Emby Server URL"), ("EmbyDirectUsernameBox", "Emby Username"), ("EmbyDirectPasswordBox", "Emby Password"),
                ("EmbySavedSourceCombo", "Saved Server"), ("EmbySavedUsernameBox", "Emby Username"), ("EmbySavedPasswordBox", "Emby Password"),
                ("PlexOAuthServerCombo", "Server"), ("PlexSavedSourceCombo", "Saved Server"), ("PlexSavedTokenBox", "Plex Auth Token"),
                ("JellyfinServerUrlBox", "Jellyfin Server URL"), ("JellyfinUsernameBox", "Jellyfin Username"), ("JellyfinPasswordBox", "Jellyfin Password"),
                ("ImportProfileCombo", "Import into profile"),
            })
            {
                var labelledBy = Microsoft.UI.Xaml.Automation.AutomationProperties.GetLabeledBy((UIElement)page.FindName(labelledField)) as TextBlock;
                Check(labelledBy?.Text == label, $"{labelledField} is labelled by '{label}', not '{labelledBy?.Text}'");
            }
            Check(!start.IsEnabled, "Start waits for an address and a username");
            url.Text = "  https://emby.example.com/emby  "; await Task.Delay(50);
            Check(!start.IsEnabled, "an address alone does not start an import");
            user.Text = "  alice  "; await Task.Delay(50);
            Invoke(page, "UpdateImportPanelVisibility");
            Check(start.IsEnabled, "an address and a username start an import with no password");
            await CheckPairedFieldsAsync(page, vm);
            await Capture(page, "emby-url-form-1440.png");
            page.Width = 560; page.UpdateLayout(); await Task.Delay(100);
            await Capture(page, "emby-url-form-560.png");
            page.Width = 1440; page.UpdateLayout();

            // The server refuses: the error shows at this form, the address is flagged when it is not a usable one, the password stays for correction.
            url.Text = "emby.example.com"; password.Password = "pw fixture "; await Task.Delay(50);
            handler.RunStatus = HttpStatusCode.UnprocessableEntity; handler.RunDetail = "Emby server address must be http or https.";
            Invoke(page, "StartImport_Click", start, new RoutedEventArgs());
            await Until(() => !vm.IsImporting);
            Invoke(page, "UpdateImportPanelVisibility");
            var errorPanel = (FrameworkElement)page.FindName("ImportStartErrorPanel");
            Check(errorPanel.Visibility == Visibility.Visible && ((TextBlock)page.FindName("ImportStartErrorText")).Text.Contains("http or https", StringComparison.Ordinal), "a refused start shows the server's reason at the form");
            Check(vm.EmbyServerUrlInvalid, "an address that is not http or https is flagged");
            Check(password.Password == "pw fixture " && vm.EmbyDirectPassword == "pw fixture ", "a refused start keeps the password for correction");
            await Capture(page, "emby-url-error-1440.png");
            page.Width = 560; page.UpdateLayout(); await Task.Delay(100);
            await Capture(page, "emby-url-error-560.png");
            page.Width = 1440; page.UpdateLayout();
            Invoke(page, "ImportEmbyMode_Click", (Button)page.FindName("ImportEmbyConnectModeBtn"), new RoutedEventArgs());
            Check(((FrameworkElement)page.FindName("ImportStartErrorPanel")).Visibility == Visibility.Collapsed, "switching mode clears the settled error");
            Invoke(page, "ImportEmbyMode_Click", direct, new RoutedEventArgs());
            Check(((FrameworkElement)page.FindName("ImportStartErrorPanel")).Visibility == Visibility.Collapsed, "coming back does not bring the old error back");

            // A started run: emby_base_url, the trimmed address and name, the password exactly as typed, no Connect session and no saved source.
            url.Text = "  https://emby.example.com/emby  "; await Task.Delay(50);
            handler.RunStatus = HttpStatusCode.Created;
            Invoke(page, "StartImport_Click", start, new RoutedEventArgs());
            await Until(() => !vm.IsImporting);
            using (var body = JsonDocument.Parse(handler.RunBody!))
            {
                var root = body.RootElement;
                Check(root.GetProperty("emby_base_url").GetString() == "https://emby.example.com/emby" && root.GetProperty("username").GetString() == "alice"
                    && root.GetProperty("password").GetString() == "pw fixture " && root.GetProperty("source").GetString() == "emby",
                    "the run sends the trimmed address and name and the password as typed");
                Check(!root.TryGetProperty("connect_session_id", out _) && !root.TryGetProperty("source_id", out _) && !root.TryGetProperty("server_id", out _),
                    "the run sends no Connect session and no saved source");
            }
            Check(password.Password.Length == 0 && vm.EmbyDirectPassword.Length == 0, "the password is cleared after a started run");
            Check(vm.EmbyServerUrl.Length > 0 && vm.EmbyDirectUsername.Length > 0, "the address and name stay for the next run");

            // An empty password is sent as an empty password.
            handler.RunBody = null;
            Invoke(page, "StartImport_Click", start, new RoutedEventArgs());
            await Until(() => !vm.IsImporting);
            using (var body = JsonDocument.Parse(handler.RunBody!))
                Check(body.RootElement.GetProperty("password").GetString() == "", "an account with no password sends an empty one");

            await CheckRunReconciliationAsync(page, vm, client, handler, start);

            // The server stops supporting it while Server URL is chosen: the page falls back to Connect.
            handler.Capability = """{"state":"available","allowed":true,"revision":4,"plex_connection_fallback":true,"max_plex_connections":8,"emby_custom_server":false}""";
            await Reload(vm);
            Invoke(page, "UpdateImportPanelVisibility");
            Check(vm.EffectiveImportEmbyMode == "connect" && panel.Visibility == Visibility.Collapsed && direct.Visibility == Visibility.Collapsed
                && ((FrameworkElement)page.FindName("ImportEmbyConnectPanel")).Visibility == Visibility.Visible, "when support goes away the page falls back to Connect");
            var find = (Button)page.FindName("EmbyConnectLoginButton");
            Check(!find.IsEnabled, "Find Servers waits for a username and a password");
            await Capture(page, "emby-url-fallback-1440.png");
            vm.EmbyConnectUsername = "alice"; ((PasswordBox)page.FindName("EmbyConnectPasswordBox")).Password = "pw"; await Task.Delay(150);
            Check(find.IsEnabled, "Find Servers is available once both are typed");

            // Official #5953/#5954: Settings > History Import shows Ratings right after Favorites when present and hides it when omitted by an older server.
            handler.RunsResponse = """{"items":[{"id":"run-ratings","source_type":"plex","status":"completed","fetched":24,"matched":20,"unmatched":4,"progress_updated":5,"history_created":12,"watchlist_added":3,"favorites_imported":4,"ratings_imported":7,"skipped":2,"warnings":[],"unmatched_samples":[],"created_at":"2026-12-08T10:00:00Z"}],"page":{"has_more":false}}""";
            vm.SelectedRunId = null; vm.DisplayRun = null;
            await Reload(vm);
            Invoke(page, "RebuildRunSummaryCard");
            var summary = (StackPanel)page.FindName("RunSummaryContainer");
            var summaryCard = (FrameworkElement)((FrameworkElement)summary.Parent).Parent;
            await Until(() => Descendants(summary).OfType<TextBlock>().Any(t => t.Text == "Ratings"));
            var metricTexts = Descendants(summary).OfType<TextBlock>().Select(t => t.Text).ToList();
            var favIdx = metricTexts.IndexOf("Favorites");
            var rateIdx = metricTexts.IndexOf("Ratings");
            var skipIdx = metricTexts.IndexOf("Skipped");
            Check(favIdx >= 0 && rateIdx > favIdx && skipIdx > rateIdx && metricTexts[rateIdx + 1] == "7",
                "Settings History Import shows Ratings (7) right after Favorites and before Skipped");
            summaryCard.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = false, VerticalAlignmentRatio = 0.2 });
            await Task.Delay(150);
            await Capture(summaryCard, "settings-history-import-ratings-1440.png");
            page.Width = 560; page.UpdateLayout(); await Task.Delay(150);
            summaryCard.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = false, VerticalAlignmentRatio = 0.2 });
            await Task.Delay(150);
            await Capture(summaryCard, "settings-history-import-ratings-560.png");
            page.Width = 1440; page.UpdateLayout();

            handler.RunsResponse = """{"items":[{"id":"run-older","source_type":"jellyfin","status":"completed","fetched":10,"matched":8,"unmatched":2,"progress_updated":1,"history_created":5,"watchlist_added":0,"favorites_imported":2,"skipped":1,"warnings":[],"unmatched_samples":[],"created_at":"2026-12-07T10:00:00Z"}],"page":{"has_more":false}}""";
            vm.SelectedRunId = null; vm.DisplayRun = null;
            await Reload(vm);
            Invoke(page, "RebuildRunSummaryCard");
            await Until(() => Descendants(summary).OfType<TextBlock>().Any(t => t.Text == "Favorites"));
            var olderTexts = Descendants(summary).OfType<TextBlock>().Select(t => t.Text).ToList();
            Check(olderTexts.Contains("Favorites") && olderTexts.Contains("Skipped") && !olderTexts.Contains("Ratings"),
                "an older-server run without ratings_imported hides the Ratings metric card");

            using var completedEvent = JsonDocument.Parse("""{"id":"run-realtime","user_id":42,"profile_id":"primary-fixture","source_type":"jellyfin","status":"completed","fetched":10,"matched":8,"created_at":"2026-12-09T10:00:00Z"}""");
            using var lateEvent = JsonDocument.Parse("""{"id":"run-realtime","user_id":42,"profile_id":"primary-fixture","source_type":"jellyfin","status":"running","fetched":10,"matched":3,"created_at":"2026-12-09T10:00:00Z"}""");
            handler.DetailResponse = lateEvent.RootElement.GetRawText();
            var failedLookup = handler.DetailGate = new RequestGate { Status = HttpStatusCode.ServiceUnavailable };
            Invoke(page, "OnImportEventFrame", "history_import", "history_import.completed", completedEvent.RootElement);
            Invoke(page, "OnImportEventFrame", "history_import", "history_import.updated", lateEvent.RootElement);
            var eventProcessed = new TaskCompletionSource();
            page.DispatcherQueue.TryEnqueue(() => eventProcessed.SetResult());
            await eventProcessed.Task.WaitAsync(TimeSpan.FromSeconds(3));
            await failedLookup.Entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            handler.DetailGate = null;
            failedLookup.Release.SetResult();
            Check(vm.ImportRuns.All(run => run.Id != "run-realtime"), "an unknown completion stays private until a personal read succeeds");
            await Until(() => vm.DisplayRun?.Id == "run-realtime");
            Check(vm.DisplayRun is { Id: "run-realtime", Status: "completed", Matched: 8 }
                && vm.ImportRuns.Single(run => run.Id == "run-realtime") is { Status: "completed", Matched: 8 }
                && Descendants(summary).OfType<TextBlock>().Any(t => t.Text == "Completed"),
                "a late running event leaves the finished history import and its progress in place");

            auth.SetCurrentUser(new() { Id = "42", Role = "admin" });
            handler.DetailResponse = """{"id":"own","user_id":"42","profile_id":"primary-fixture","source_type":"plex","status":"running","created_at":"2026-12-10T10:00:00Z"}""";
            var reads = handler.DetailReads;
            using var snapshot = JsonDocument.Parse("""[{"id":"own","user_id":42,"profile_id":"primary-fixture","source_type":"plex","status":"running","matched":4,"created_at":"2026-12-10T10:00:00Z"},{"id":"foreign","user_id":77,"profile_id":"primary-fixture","status":"running"}]""");
            Invoke(page, "OnImportEventSnapshot", "history_import", snapshot.RootElement);
            await Until(() => vm.DisplayRun?.Id == "own");
            vm.ApplyImportRunUpdate(new() { Id = "own", UserId = 77, ProfileId = "primary-fixture", Status = "completed" });
            vm.ApplyImportRunUpdate(new() { Id = "own", UserId = 42, ProfileId = "different", Status = "completed" });
            Check(vm.DisplayRun is { Id: "own", Status: "running", Matched: 4 } && handler.DetailReads == reads + 1
                && vm.ImportRuns.All(run => run.Id != "foreign"), "administrator events only update verified personal runs with the same account and profile");

            var staleList = handler.ListGate = new RequestGate();
            var pendingList = vm.LoadImportRunsCommand.ExecuteAsync(null);
            await staleList.Entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            handler.RunsResponse = """{"items":[{"id":"own","user_id":"42","profile_id":"primary-fixture","source_type":"plex","status":"completed","matched":8,"created_at":"2026-12-10T10:00:00Z"}],"page":{"has_more":false}}""";
            using var empty = JsonDocument.Parse("[]");
            Check(client.TryInvalidateAccessContext(client.CaptureContext(), out _, transportCatchUp: true),
                "transport catch-up retires the pre-reconnect requests");
            Invoke(page, "OnImportEventSnapshot", "history_import", empty.RootElement);
            handler.ListGate = null;
            page.DispatcherQueue.TryEnqueue(() => staleList.Release.SetResult());
            await pendingList.WaitAsync(TimeSpan.FromSeconds(3));
            await Until(() => vm.DisplayRun is { Id: "own", Status: "completed", Matched: 8 });
            Check(vm.ImportRuns.Single(run => run.Id == "own").IsTerminal,
                "an empty reconnect snapshot refreshes personal history for a completion missed offline");

            Program.Log("History import Server URL: capability, modes, form, request, error scope, cleared password, fallback and ratings count passed.");
        }
        finally
        {
            parent.Children.Remove(page);
            await Task.Delay(100);
            field.SetValue(null, previous);
        }
    }

    private static async Task CheckRunReconciliationAsync(SettingsPage page, SettingsViewModel vm, SiloApiClient client, ImportHandler handler, Button start)
    {
        handler.RunsResponse = """{"items":[{"id":"run-fixture","user_id":"42","profile_id":"primary-fixture","source_type":"emby","status":"running","created_at":"2026-12-01T10:00:00Z"}],"page":{"has_more":false}}""";
        await Reload(vm);
        handler.RunsResponse = """{"items":[],"page":{"has_more":false}}""";
        var list = handler.ListGate = new RequestGate();
        var refresh = vm.LoadImportRunsCommand.ExecuteAsync(null);
        await list.Entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        handler.StartResponse = """{"id":"second","user_id":"42","profile_id":"primary-fixture","source_type":"emby","status":"queued","created_at":"2026-12-02T10:00:00Z"}""";
        await vm.StartImportCommand.ExecuteAsync(null);
        vm.ApplyImportRunUpdate(new() { Id = "run-fixture", UserId = 42, ProfileId = "primary-fixture", SourceType = "emby",
            Status = "running", Fetched = 5, CreatedAt = "2026-12-01T10:00:00Z" });
        list.Release.SetResult();
        await refresh;
        handler.ListGate = null;
        Check(vm.ImportRuns.Select(run => run.Id).SequenceEqual(["second", "run-fixture"]) && vm.ImportRuns[1].Fetched == 5
            && vm.SelectedRunId == "second" && ReferenceEquals(vm.DisplayRun, vm.ImportRuns[0]),
            "a delayed list keeps the advanced row and the intervening successful start selected and newest first");

        const string started = "2026-12-02T10:01:00Z";
        vm.ApplyImportRunUpdate(new() { Id = "second", UserId = 42, ProfileId = "primary-fixture", Status = "running", Fetched = 10, StartedAt = started });
        handler.DetailResponse = """{"id":"second","user_id":"42","profile_id":"primary-fixture","source_type":"emby","status":"queued","fetched":10,"started_at":"2026-12-02T10:01:00Z","created_at":"2026-12-02T10:00:00Z"}""";
        var reads = handler.DetailReads;
        for (int i = 0; i < 3; i++)
            vm.ApplyImportRunUpdate(new() { Id = "second", UserId = 42, ProfileId = "primary-fixture", Status = "queued", Fetched = 10, StartedAt = started });
        Check(vm.DisplayRun?.Status == "running", "a socket requeue waits for confirmation");
        await Until(() => vm.DisplayRun?.Status == "queued");
        var summary = (StackPanel)page.FindName("RunSummaryContainer");
        Check(handler.DetailReads == reads + 1 && vm.DisplayRun?.StartedAt == started && Descendants(summary).OfType<TextBlock>().Any(t => t.Text == "Queued"),
            "one personal read confirms a checkpoint requeue without any further events");

        var queuedResponse = handler.DetailResponse;
        handler.DetailResponse = queuedResponse.Replace("queued", "running");
        var restart = handler.DetailGate = new RequestGate();
        vm.ApplyImportRunUpdate(new() { Id = "second", UserId = 42, ProfileId = "primary-fixture", Status = "running", Fetched = 10, StartedAt = started });
        await restart.Entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        vm.ApplyImportRunUpdate(new() { Id = "second", UserId = 42, ProfileId = "primary-fixture", Status = "queued", Fetched = 10, StartedAt = started });
        var secondQueue = vm.DisplayRun;
        handler.DetailResponse = queuedResponse;
        var recheck = handler.DetailGate = new RequestGate();
        restart.Release.SetResult();
        await recheck.Entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Check(ReferenceEquals(vm.DisplayRun, secondQueue) && vm.DisplayRun?.Status == "queued",
            "a delayed restart read cannot replace a newer checkpoint requeue while it is rechecked");
        handler.DetailGate = null;
        recheck.Release.SetResult();
        await Until(() => !ReferenceEquals(vm.DisplayRun, secondQueue) && vm.DisplayRun?.Status == "queued");

        vm.ApplyImportRunUpdate(new() { Id = "second", UserId = 42, ProfileId = "primary-fixture", Status = "running", Fetched = 11, StartedAt = started });
        handler.DetailResponse = queuedResponse.Replace("\"fetched\":10", "\"fetched\":11");
        reads = handler.DetailReads;
        var failure = handler.DetailGate = new RequestGate { Status = HttpStatusCode.ServiceUnavailable };
        vm.ApplyImportRunUpdate(new() { Id = "second", UserId = 42, ProfileId = "primary-fixture", Status = "queued", Fetched = 11, StartedAt = started });
        await failure.Entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        vm.ApplyImportRunUpdate(new() { Id = "second", UserId = 42, ProfileId = "primary-fixture", Status = "queued", Fetched = 11, StartedAt = started });
        handler.DetailGate = null;
        failure.Release.SetResult();
        await Until(() => vm.DisplayRun is { Status: "queued", Fetched: 11 });
        Check(handler.DetailReads == reads + 2, "a failed confirmation honors the queued event that arrived during the read");

        vm.ApplyImportRunUpdate(new() { Id = "second", UserId = 42, ProfileId = "primary-fixture", Status = "running", Fetched = 12, StartedAt = started });
        handler.DetailResponse = queuedResponse.Replace("\"fetched\":10", "\"fetched\":12");
        handler.RateLimitNextDetail(TimeSpan.FromSeconds(2));
        reads = handler.DetailReads;
        vm.ApplyImportRunUpdate(new() { Id = "second", UserId = 42, ProfileId = "primary-fixture", Status = "queued", Fetched = 12, StartedAt = started });
        await Until(() => handler.DetailReads == reads + 1);
        handler.RunsResponse = """{"items":[{"id":"run-fixture","user_id":"42","profile_id":"primary-fixture","source_type":"emby","status":"running","fetched":5,"created_at":"2026-12-01T10:00:00Z"}],"page":{"has_more":false}}""";
        var reconnect = handler.ListGate = new RequestGate();
        using var empty = JsonDocument.Parse("[]");
        Check(client.TryInvalidateAccessContext(client.CaptureContext(), out _, transportCatchUp: true),
            "transport catch-up replaces the pending rate-limited confirmation");
        Invoke(page, "OnImportEventSnapshot", "history_import", empty.RootElement);
        await reconnect.Entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        handler.ListGate = null;
        reconnect.Release.SetResult();
        await Until(() => vm.DisplayRun is { Status: "queued", Fetched: 12 });
        // The handler returns another 429 for every early read, so exactly one retry must succeed.
        Check(handler.DetailReads == reads + 2, "a requeue honors Retry-After across reconnect when the list omits the selected run");

        void Requeue(int fetched) => vm.ApplyImportRunUpdate(new() { Id = "second", UserId = 42, ProfileId = "primary-fixture",
            Status = "queued", Fetched = fetched, StartedAt = started });

        foreach (var snapshotFirst in new[] { false, true })
        {
            var fetched = snapshotFirst ? 14 : 13;
            vm.ApplyImportRunUpdate(new() { Id = "second", UserId = 42, ProfileId = "primary-fixture", Status = "running", Fetched = fetched, StartedAt = started });
            handler.DetailResponse = queuedResponse.Replace("\"fetched\":10", $"\"fetched\":{fetched}");
            reads = handler.DetailReads;
            var limited = handler.DetailGate = new RequestGate();
            Requeue(fetched);
            await limited.Entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Check(client.TryInvalidateAccessContext(client.CaptureContext(), out _, transportCatchUp: true),
                "transport catch-up retires an in-flight confirmation");
            if (snapshotFirst)
            {
                var snapshotList = handler.ListGate = new RequestGate();
                Invoke(page, "OnImportEventSnapshot", "history_import", empty.RootElement);
                await snapshotList.Entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
                handler.ListGate = null;
                snapshotList.Release.SetResult();
            }
            handler.DetailGate = null;
            handler.RateLimitNextDetail(TimeSpan.FromSeconds(1));
            limited.Release.SetResult();
            await Until(() => vm.DisplayRun is { Status: "queued" } run && run.Fetched == fetched);
            Check(handler.DetailReads == reads + 2, snapshotFirst
                ? "a replacement already waiting when the retired GET returns 429 honors the new deadline"
                : "an in-flight 429 hands off its confirmation and deadline without waiting for a reconnect snapshot");
        }

        vm.ApplyImportRunUpdate(new() { Id = "second", UserId = 42, ProfileId = "primary-fixture", Status = "running", Fetched = 15, StartedAt = started });
        handler.DetailResponse = queuedResponse.Replace("\"fetched\":10", "\"fetched\":15");
        reads = handler.DetailReads;
        var firstFailure = handler.DetailGate = new RequestGate { Status = HttpStatusCode.ServiceUnavailable };
        Requeue(15);
        await firstFailure.Entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        var secondFailure = handler.DetailGate = new RequestGate { Status = HttpStatusCode.ServiceUnavailable };
        firstFailure.Release.SetResult();
        await secondFailure.Entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        var finalAttempt = handler.DetailGate = new RequestGate();
        secondFailure.Release.SetResult();
        await finalAttempt.Entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        handler.DetailGate = null;
        handler.RateLimitNextDetail(TimeSpan.FromSeconds(1));
        finalAttempt.Release.SetResult();
        // Wait for retirement, so the next event starts a new check rather than setting Pending on the last GET.
        var checks = (System.Collections.IDictionary)typeof(SettingsViewModel).GetField("_importRunChecks", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(vm)!;
        await Until(() => !checks.Contains("second"));
        Check(handler.DetailReads == reads + 3 && vm.DisplayRun?.Status == "running", "a final 429 stops automatic confirmation retries");
        Requeue(15);
        await Until(() => vm.DisplayRun is { Status: "queued", Fetched: 15 });
        Check(handler.DetailReads == reads + 4, "a new event respects the final failed attempt's Retry-After");

        vm.SelectRunForDisplay(vm.ImportRuns.Single(run => run.Id == "run-fixture"));
        handler.StartResponse = """{"id":"third","user_id":"42","profile_id":"primary-fixture","source_type":"emby","status":"queued","created_at":"2026-12-03T10:00:00Z"}""";
        handler.DetailResponse = handler.StartResponse;
        var post = handler.StartGate = new RequestGate();
        Invoke(page, "StartImport_Click", start, new RoutedEventArgs());
        await post.Entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        using var early = JsonDocument.Parse("""{"id":"third","user_id":42,"profile_id":"primary-fixture","source_type":"emby","status":"completed","matched":9,"created_at":"2026-12-03T10:00:00Z"}""");
        Invoke(page, "OnImportEventFrame", "history_import", "history_import.completed", early.RootElement);
        await Until(() => vm.ImportRuns.Any(run => run.Id == "third" && run.IsTerminal));
        Check(vm.DisplayRun?.Id == "run-fixture" && Descendants(summary).OfType<TextBlock>().Any(t => t.Text == "Running"),
            "the historical selection remains visible until the start is acknowledged");
        post.Release.SetResult();
        await Until(() => !vm.IsImporting);
        handler.StartGate = null;
        var rows = ((Panel)page.FindName("ImportRunsContainer")).Children.OfType<Button>().ToArray();
        Check(vm.SelectedRunId == "third" && vm.DisplayRun is { Id: "third", Status: "completed", Matched: 9 }
            && ReferenceEquals(vm.DisplayRun, vm.ImportRuns.Single(run => run.Id == "third")) && vm.ImportRuns[0].Id == "third"
            && Descendants(summary).OfType<TextBlock>().Any(t => t.Text == "Completed")
            && rows.Length == 3 && ((Border)rows[0].Content).BorderThickness.Left == 2
            && rows.Skip(1).All(row => ((Border)row.Content).BorderThickness.Left == 1),
            "reusing the early completion moves both the rendered summary and active border to the new run");
    }

    /// <summary>The colour drawn inside a box, just in from its left border, where no text or placeholder sits.</summary>
    private static async Task<string> FillAsync(FrameworkElement box)
    {
        box.UpdateLayout();
        var bitmap = new RenderTargetBitmap();
        await bitmap.RenderAsync(box);
        var pixels = (await bitmap.GetPixelsAsync()).ToArray();
        var x = Math.Min(bitmap.PixelWidth - 1, (int)Math.Round(5 * bitmap.PixelWidth / Math.Max(1, box.ActualWidth)));
        var y = bitmap.PixelHeight / 2;
        var at = (y * bitmap.PixelWidth + x) * 4;
        return $"#{pixels[at + 2]:X2}{pixels[at + 1]:X2}{pixels[at]:X2}";
    }

    /// <summary>
    /// Fields drawn side by side in a form share their top and height and look the same (the label above each too); fields stacked at a narrow width share
    /// their left and right edges. Checked for Emby Connect, Server URL and Saved Server, and for Jellyfin, at 1440 and 560 px.
    /// </summary>
    private static async Task CheckPairedFieldsAsync(SettingsPage page, SettingsViewModel vm)
    {
        var problems = new List<string>();
        var shownSource = vm.ImportSourceType; var shownMode = vm.ImportEmbyMode;
        foreach (var (source, mode, left, right) in new[]
        {
            ("emby", "connect", "EmbyConnectUsernameBox", "EmbyConnectPasswordBox"), ("emby", "direct", "EmbyDirectUsernameBox", "EmbyDirectPasswordBox"),
            ("emby", "saved", "EmbySavedUsernameBox", "EmbySavedPasswordBox"), ("jellyfin", "connect", "JellyfinUsernameBox", "JellyfinPasswordBox"),
        })
        {
            vm.ImportSourceType = source; vm.ImportEmbyMode = mode;
            Invoke(page, "UpdateImportPanelVisibility");
            foreach (var width in new double[] { 1440, 560 })
            {
                page.Width = width; page.UpdateLayout(); await Task.Delay(250); page.UpdateLayout();
                var a = (FrameworkElement)page.FindName(left); var b = (FrameworkElement)page.FindName(right);
                var tag = $"[{width:0}] {left}/{right}";
                if (a.ActualHeight <= 0 || b.ActualHeight <= 0) { problems.Add(tag + " are not shown"); continue; }
                (double X, double Y) At(FrameworkElement element) { var p = element.TransformToVisual(page).TransformPoint(new Windows.Foundation.Point(0, 0)); return (p.X, p.Y); }
                var (ax, ay) = At(a); var (bx, by) = At(b);
                var labelA = ((Panel)a.Parent).Children[0] as FrameworkElement; var labelB = ((Panel)b.Parent).Children[0] as FrameworkElement;
                if (labelA != null && labelB != null && Math.Abs(labelA.ActualHeight - labelB.ActualHeight) > 0.5) problems.Add($"{tag} labels differ in height ({labelA.ActualHeight:0.#} vs {labelB.ActualHeight:0.#}; {(labelA as TextBlock)?.FontSize}/{(labelA as TextBlock)?.LineHeight}/{(labelA as TextBlock)?.FontFamily?.Source}/{(labelA as TextBlock)?.Text?.Length} {(labelA as TextBlock)?.Text} vs {(labelB as TextBlock)?.FontSize}/{(labelB as TextBlock)?.LineHeight}/{(labelB as TextBlock)?.FontFamily?.Source}/{(labelB as TextBlock)?.Text?.Length}; w {labelA.ActualWidth:0.#} vs {labelB.ActualWidth:0.#})");
                if (width == 1440) { var fillA = await FillAsync(a); var fillB = await FillAsync(b); if (fillA != fillB) problems.Add($"{tag} are filled differently ({fillA} vs {fillB})"); }
                var sideBySide = Math.Abs(ax - bx) > 10;
                if (sideBySide)
                {
                    if (Math.Abs(ay - by) > 0.5 || Math.Abs(a.ActualHeight - b.ActualHeight) > 0.5) problems.Add($"{tag} differ in top/height ({ay:0.#}+{a.ActualHeight:0.#} vs {by:0.#}+{b.ActualHeight:0.#}; labels {(labelA == null ? -1 : At(labelA).Y):0.#}+{labelA?.ActualHeight:0.#} vs {(labelB == null ? -1 : At(labelB).Y):0.#}+{labelB?.ActualHeight:0.#}; margins {a.Margin} vs {b.Margin}; parents {((FrameworkElement)a.Parent).ActualHeight:0.#} vs {((FrameworkElement)b.Parent).ActualHeight:0.#})");
                    if (labelA != null && labelB != null && Math.Abs(At(labelA).Y - At(labelB).Y) > 0.5) problems.Add($"{tag} labels differ in top ({At(labelA).Y:0.#} vs {At(labelB).Y:0.#})");
                }
                else if (Math.Abs(ax - bx) > 0.5 || Math.Abs(ax + a.ActualWidth - (bx + b.ActualWidth)) > 0.5) problems.Add($"{tag} stacked fields differ in width ({ax:0.#}..{ax + a.ActualWidth:0.#} vs {bx:0.#}..{bx + b.ActualWidth:0.#})");
                static string Look(Control box) => $"{((box.Background as SolidColorBrush)?.Color.ToString() ?? "-")}/{((box.BorderBrush as SolidColorBrush)?.Color.ToString() ?? "-")}/{box.BorderThickness.Left}/{box.CornerRadius.TopLeft}/{box.FontSize}/{box.Padding.Left}";
                if (a is Control controlA && b is Control controlB && Look(controlA) != Look(controlB)) problems.Add($"{tag} are drawn differently ({Look(controlA)} vs {Look(controlB)})");
            }
        }
        page.Width = 1440; page.UpdateLayout();
        vm.ImportSourceType = shownSource; vm.ImportEmbyMode = shownMode;
        Invoke(page, "UpdateImportPanelVisibility");
        Check(problems.Count == 0, "paired fields share their top, height and look" + (problems.Count == 0 ? "" : ": " + string.Join("; ", problems)));
    }

    private static void Check(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException("History import Server URL failed: " + message);
        Program.Log("PASS: " + message);
    }

    private static async Task Reload(SettingsViewModel vm)
    {
        await Until(() => !vm.IsLoadingImportSources);
        await vm.LoadImportTabAsync();
        await Until(() => !vm.IsLoadingImportSources);
    }

    private static async Task Until(Func<bool> done)
    {
        for (var i = 0; i < 150 && !done(); i++) await Task.Delay(20);
        if (!done()) throw new TimeoutException("History import Server URL fixture did not settle.");
    }

    private static void Invoke(object target, string name, params object[] args) =>
        target.GetType().GetMethod(name, BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(target, args);

    private static IEnumerable<FrameworkElement> Descendants(FrameworkElement root)
    {
        yield return root;
        var children = root switch
        {
            Panel panel => panel.Children.OfType<FrameworkElement>(),
            Border { Child: FrameworkElement child } => new[] { child },
            _ => Enumerable.Empty<FrameworkElement>(),
        };
        foreach (var child in children)
            foreach (var descendant in Descendants(child)) yield return descendant;
    }

    private static async Task Capture(FrameworkElement element, string name)
    {
        element.UpdateLayout();
        await Task.Delay(120);
        var bitmap = new RenderTargetBitmap();
        await bitmap.RenderAsync(element);
        var pixels = await bitmap.GetPixelsAsync();
        var folder = await StorageFolder.GetFolderFromPathAsync(Path.GetFullPath(Program.ResultDirectory));
        var file = await folder.CreateFileAsync(name, CreationCollisionOption.ReplaceExisting);
        using var stream = await file.OpenAsync(FileAccessMode.ReadWrite);
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream);
        encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied, (uint)bitmap.PixelWidth, (uint)bitmap.PixelHeight, 96, 96, pixels.ToArray());
        await encoder.FlushAsync();
    }

    private sealed class RequestGate
    {
        public HttpStatusCode Status = HttpStatusCode.OK;
        public readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task WaitAsync(CancellationToken ct)
        {
            Entered.TrySetResult();
            return Release.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        }
    }

    private sealed class ImportHandler : HttpMessageHandler
    {
        public string Capability = "{}";
        public string RunsResponse = """{"items":[],"page":{"has_more":false}}""";
        public string StartResponse = """{"id":"run-fixture","user_id":"42","profile_id":"primary-fixture","source_type":"emby","status":"queued"}""";
        public string DetailResponse = "{}";
        public int DetailReads;
        private TimeSpan _detailRetryAfter;
        private readonly System.Diagnostics.Stopwatch _detailRateLimit = new();
        public void RateLimitNextDetail(TimeSpan retryAfter)
        {
            _detailRateLimit.Reset();
            _detailRetryAfter = retryAfter;
        }
        public RequestGate? ListGate, StartGate, DetailGate;
        public HttpStatusCode RunStatus = HttpStatusCode.Created;
        public string RunDetail = "";
        public string? RunBody;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/api/v2/history-imports/capability") return Json(Capability);
            if (path == "/api/v2/history-imports/sources")
                return Json("""{"items":[{"id":1,"name":"Home Emby","source_type":"emby","enabled":true}],"page":{"has_more":false}}""");
            if (path == "/api/v2/history-imports/runs" && request.Method == HttpMethod.Get)
            {
                var body = RunsResponse;
                if (ListGate != null) await ListGate.WaitAsync(ct);
                return Json(body);
            }
            if (path.StartsWith("/api/v2/history-imports/runs/", StringComparison.Ordinal) && request.Method == HttpMethod.Get)
            {
                Interlocked.Increment(ref DetailReads);
                var body = DetailResponse;
                var gate = DetailGate;
                if (gate != null) await gate.WaitAsync(ct);
                if (_detailRateLimit.Elapsed < _detailRetryAfter)
                {
                    _detailRateLimit.Start();
                    var limited = Json("{}", HttpStatusCode.TooManyRequests);
                    limited.Headers.RetryAfter = new(_detailRetryAfter);
                    return limited;
                }
                return Json(body, gate?.Status ?? HttpStatusCode.OK);
            }
            if (path == "/api/v2/history-imports/runs" && request.Method == HttpMethod.Post)
            {
                RunBody = await request.Content!.ReadAsStringAsync(ct);
                if (StartGate != null) await StartGate.WaitAsync(ct);
                return RunStatus == HttpStatusCode.Created
                    ? Json(StartResponse, RunStatus)
                    : Json(JsonSerializer.Serialize(new { title = "Unprocessable", status = (int)RunStatus, detail = RunDetail }), RunStatus);
            }
            if (path.EndsWith("/profiles", StringComparison.Ordinal))
                return Json("""{"items":[{"id":"primary-fixture","name":"Primary","is_primary":true}],"profiles":[{"id":"primary-fixture","name":"Primary","is_primary":true}]}""");
            return Json("{}");
        }

        private static HttpResponseMessage Json(string body, HttpStatusCode status = HttpStatusCode.OK) =>
            new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    }
}
