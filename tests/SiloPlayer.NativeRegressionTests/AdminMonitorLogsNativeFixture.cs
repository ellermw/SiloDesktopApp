using System.Net;
using System.Reflection;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Admin;
using SiloPlayer.Core.Models.Auth;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Admin;
using SiloPlayer.Services;
using SiloPlayer.Helpers;
using SiloPlayer.Views.Admin;
using Windows.Graphics.Imaging;
using Windows.Storage;

internal static partial class AdminMonitorLogsNativeFixture
{
    private static readonly List<string> Failures = [];
    private const string Log = "Synthetic playback started";
    private const string AppEntry = "{\"id\":\"41\",\"timestamp\":\"2026-11-14T12:00:00Z\",\"level\":\"info\",\"component\":\"ffmpeg\",\"message\":\"Synthetic playback started\",\"node_id\":\"synthetic-node\",\"playback_session_id\":\"synthetic-playback\",\"request_id\":\"req-1\",\"attrs\":{\"status\":200,\"duration_ms\":12,\"path\":\"/api/v2/playback\"}}";
    private const string AuditEntry = "{\"id\":\"42\",\"timestamp\":\"2026-11-14T12:00:01Z\",\"method\":\"PATCH\",\"path\":\"/api/v2/profiles/synthetic\",\"status_code\":200,\"action\":\"profile.updated\",\"user_id\":\"1\",\"target_type\":\"profile\",\"target_id\":\"synthetic\",\"changes\":[{\"field\":\"pin\",\"before\":\"false\",\"after\":\"true\"}]}";
    private const string Report = "{\"id\":\"report-1\",\"short_id\":\"ABC123\",\"user_id\":\"1\",\"profile_id\":\"synthetic\",\"state\":\"ready\",\"captured_at\":\"2026-11-14T11:00:00Z\",\"received_at\":\"2026-11-14T12:00:00Z\",\"report_type\":\"crash\",\"platform\":\"android-tv\",\"app_version\":\"1.2.3\",\"app_build\":\"123\",\"crash_summary\":\"Synthetic renderer stopped\",\"playback_session_ids\":[\"synthetic-playback\"],\"blob_bytes\":2048,\"uncompressed_bytes\":8192}";
    internal static async Task RunAsync(Window window)
    {
        Failures.Clear(); var server = new Server(); using var http = new HttpClient(server); var client = new SiloApiClient(http); client.SetBaseUrl("https://fixture.invalid");
        using var auth = new AuthService(client, new AuthApi(client)); auth.SetTokens("synthetic-access", "synthetic-refresh", 86400); auth.SetCurrentUser(new UserInfo { Id = "1", Username = "synthetic-admin", Role = "admin" }); auth.SelectProfile("p1", null, new Profile { Id = "p1", Name = "Primary", IsPrimary = true });
        using var authority = new AdminMonitorAuthority(client, auth); var api = new AdminMonitorApi(client); var sockets = new List<Socket>(); var stream = new LogsStreamClient(api, () => { var socket = new Socket(server); sockets.Add(socket); return socket; });
        using var activity = new ServerActivityStore(api, authority, new IdleRealtime());
        var navigation = new NavigationService();
        await using var services = new ServiceCollection().AddSingleton(navigation).AddSingleton(activity).AddSingleton(client).AddSingleton(auth).AddSingleton(authority).AddSingleton(api).AddSingleton(stream).AddSingleton(new LoggingDisclosurePreferences()).AddSingleton(new SettingsService(Program.ResultDirectory)).BuildServiceProvider();
        var servicesField = typeof(SiloPlayer.App).GetField("_services", BindingFlags.NonPublic | BindingFlags.Static)!; var previousServices = servicesField.GetValue(null); var previousContent = window.Content; servicesField.SetValue(null, services);
        new ThemeService(new SettingsService(Program.ResultDirectory), new SettingsApi(client)).ApplyTheme("midnight-cinema");
        var frame = new Frame { Background = (Brush)Application.Current.Resources["AppBackgroundBrush"] }; window.Content = frame; navigation.Frame = frame;
        try
        {
            frame.Navigate(typeof(AdminLogsPage), new AdminRouteRequest(AdminRoute.ServerLog, new Dictionary<string, string> { ["playback_session_id"] = "synthetic-playback", ["focus"] = "playback" })); var logs = (AdminLogsPage)frame.Content;
            await Until(() => logs.Controller?.State.AppRows.Count == 1); Check(logs.Controller?.State.Connection == "live", "Server Log accepted the captured ticket/socket snapshot");
            Check(ReferenceEquals(((Grid)logs.Content).Children.OfType<ScrollViewer>().Single().Content, logs.MonitorScrollContent), "Server Log restart insertion seam is in the main scroll body");
            await CheckPlaybackSummaryAsync(logs, server);
            var socketsBeforeFilter = sockets.Count;
            var filter = Find<TextBox>(logs, "LogsFilter_message"); filter.Focus(FocusState.Programmatic); filter.Text = "Synthetic"; await Until(() => logs.Controller?.State.AppRows.Count == 1 && logs.Controller.State.Query.Message == "Synthetic" && sockets.Count > socketsBeforeFilter); Check(ReferenceEquals(filter, Find<TextBox>(logs, "LogsFilter_message")), "filters remain mounted during stream replacement");
            await CaptureSizes(window, frame, "admin-logs-populated");
            Invoke(Find<Button>(logs, "LogsHistory_browse")); await Until(() => logs.Controller?.State.History == true && logs.Controller.State.Loading == false); Check(logs.Controller?.State.Page == 1, "history begins at a fresh first page"); await CaptureFour(window, frame, "admin-logs-history");
            Invoke(Find<Button>(logs, "LogsHistory_returnToLive")); await Until(() => logs.Controller?.State.History == false && logs.Controller.State.AppRows.Count == 1);
            await Task.Delay(250); logs.UpdateLayout();
            var row = All(logs).OfType<Button>().First(button => AutomationProperties.GetName(button) == Log); Invoke(row); await Task.Delay(100); Check(All(logs).OfType<TextBlock>().Any(text => text.Text.Contains("Attributes")), "operational detail sheet renders attributes"); await CaptureFour(window, frame, "admin-logs-detail"); Invoke(Find<Button>(logs, "LogsDetailClose"));
            await CheckLiveRowsAsync(window, logs, server, sockets[^1]);
            Invoke(Find<Button>(logs, "LogsAuditTab")); await Until(() => logs.Controller?.State.AuditRows.Count == 1); Check(All(logs).OfType<TextBlock>().Any(text => text.Text == "pin: set"), "audit PIN markers use pinned safe wording"); await CaptureFour(window, frame, "admin-logs-audit");
            await CheckAuditReplayAsync(logs, sockets[^1]);
            Program.Log($"Synthetic pre-retirement filter: {logs.Controller!.State.Query.Message}; input: {filter.Text}");
            var logsOwner = logs.Controller!.State.Owner!;
            var oldSockets = sockets.ToArray();
            client.InvalidateAccessContext();
            await Until(() => logs.Controller.State.Owner is { IsCurrent: true } owner && !ReferenceEquals(owner, logsOwner) && logs.Controller.State.AuditRows.Count == 1);
            Check(!logsOwner.IsCurrent && oldSockets.All(socket => socket.Aborted), "log access invalidation retires the old owner and sockets");
            Check(logs.Controller.State.Stream == "audit" && logs.Controller.State.Query.Message == "Synthetic", $"log recapture retains the selected tab and filters (stream={logs.Controller.State.Stream}, message={logs.Controller.State.Query.Message}, input={filter.Text})");
            foreach (var mode in new[] { "empty", "error", "loading" }) { server.Mode = mode; _ = logs.Controller!.ReconnectAsync(); await Task.Delay(400); await CaptureFour(window, frame, "admin-logs-" + mode); } server.Mode = "populated";
            frame.Navigate(typeof(AdminDiagnosticsPage), new AdminRouteRequest(AdminRoute.ClientDiagnostics)); var diagnostics = (AdminDiagnosticsPage)frame.Content; await Until(() => diagnostics.Controller?.State.Reports.Count == 1); Check(sockets.All(socket => socket.Aborted), "unloading Server Log aborts all sockets");
            Check(ReferenceEquals(((Grid)diagnostics.Content).Children.OfType<ScrollViewer>().Single().Content, diagnostics.MonitorScrollContent), "Diagnostics restart insertion seam is in the main scroll body");
            await Until(() => diagnostics.Controller!.State is { Loading: false, StatusLoading: false });
            await Task.Delay(100); // Drain initial queued renders before exercising imperative feedback alone.
            var feedback = Find<ContentControl>(diagnostics, "LogsActionFeedback");
            var presentFeedback = feedback.GetType().GetMethod("Present", BindingFlags.Instance | BindingFlags.NonPublic)!;
            foreach (var isError in new[] { false, true })
            {
                object?[] outcome = isError ? ["Synthetic conflict", null] : [null, "Synthetic saved"];
                presentFeedback.Invoke(feedback, outcome);
                Check(feedback.Visibility == Visibility.Visible, "new controller outcome shows feedback");
                await ExpireFeedback(feedback);
                presentFeedback.Invoke(feedback, outcome);
                Check(feedback.Visibility == Visibility.Collapsed, "unchanged controller outcome stays dismissed after expiry");
                presentFeedback.Invoke(feedback, new object?[] { null, null });
                presentFeedback.Invoke(feedback, outcome);
                Check(feedback.Visibility == Visibility.Visible, "cleared controller state rearms identical feedback");
            }
            var showFeedback = feedback.GetType().GetMethod("Show", BindingFlags.Instance | BindingFlags.NonPublic)!;
            showFeedback.Invoke(feedback, new object?[] { "Synthetic download failure", null });
            Check(feedback.Visibility == Visibility.Visible, "imperative action failure shows feedback");
            await ExpireFeedback(feedback);
            showFeedback.Invoke(feedback, new object?[] { "Synthetic download failure", null });
            Check(feedback.Visibility == Visibility.Visible, "identical imperative failure shows feedback again after expiry without a render");
            await ExpireFeedback(feedback);
            presentFeedback.Invoke(feedback, new object?[] { "Synthetic conflict", null });
            Check(feedback.Visibility == Visibility.Collapsed, "imperative feedback does not rearm a lasting controller outcome");
            feedback.GetType().GetMethod("Clear", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(feedback, null);
            await CaptureSizes(window, frame, "admin-diagnostics-populated"); await diagnostics.Controller!.SelectAsync("report-1"); await Task.Delay(100); Check(All(diagnostics).OfType<TextBlock>().Any(text => text.Text.Contains("Synthetic Device")), "diagnostic detail renders device manifest"); await CaptureFour(window, frame, "admin-diagnostics-ready");
            Invoke(Find<Button>(diagnostics, "LogsDetailClose")); server.Receiving = true; await diagnostics.Controller.SelectAsync("report-1"); await Task.Delay(100); Check(!Find<Button>(diagnostics, "DiagnosticsDownload").IsEnabled, "receiving diagnostic report cannot download"); await CaptureFour(window, frame, "admin-diagnostics-receiving"); Invoke(Find<Button>(diagnostics, "LogsDetailClose")); server.Receiving = false;
            var user = Find<TextBox>(diagnostics, "DiagnosticsFilter_user"); user.Text = "1e2"; Invoke(Find<Button>(diagnostics, "DiagnosticsApply")); await Task.Delay(100); Check(diagnostics.Controller.State.Query.UserId == null, "invalid filter does not replace applied query"); user.Text = "12"; Invoke(Find<Button>(diagnostics, "DiagnosticsApply")); await Until(() => diagnostics.Controller.State.Query.UserId == "12");
            var diagnosticsOwner = diagnostics.Controller.State.Owner!;
            client.InvalidateAccessContext();
            await Until(() => diagnostics.Controller.State.Owner is { IsCurrent: true } owner && !ReferenceEquals(owner, diagnosticsOwner) && diagnostics.Controller.State.Reports.Count == 1);
            Check(!diagnosticsOwner.IsCurrent && diagnostics.Controller.State.Query.UserId == "12", "diagnostics recaptures and reloads the applied query after access invalidation");
            foreach (var mode in new[] { "empty", "error", "loading" }) { server.Mode = mode; _ = diagnostics.Controller.RefreshAsync(); await Task.Delay(250); await CaptureFour(window, frame, "admin-diagnostics-" + mode); } server.Mode = "populated";
            await CheckManagedLoggingAsync(window, frame, server);
            server.Mode = "loading"; frame.Navigate(typeof(AdminLoggingSettingsPage), new AdminRouteRequest(AdminRoute.LoggingSettings)); await Task.Delay(100); Check(All(frame).OfType<Border>().Count(item => Math.Abs(item.Height - 40) < 0.1) >= 5, "Logging first load uses five skeleton rows"); await Capture(frame, "admin-logging-loading.png"); server.Mode = "populated";
            frame.Navigate(typeof(AdminLoggingSettingsPage), new AdminRouteRequest(AdminRoute.LoggingSettings)); var logging = (AdminLoggingSettingsPage)frame.Content; await Until(() => logging.Controller?.State.Loaded == true);
            Check(ReferenceEquals(((Grid)logging.Content).Children.OfType<ScrollViewer>().Single().Content, logging.MonitorScrollContent), "Logging restart insertion seam is in the main scroll body");
            var loggingOwner = logging.Controller!.State.Owner!;
            logging.Controller.Set("opslog.retention_days", "99");
            client.SetProfile("p1", "synthetic-replaced-proof");
            Check(logging.Controller.State.DirtyKeys.Count == 1 && !loggingOwner.IsCurrent, "silent proof replacement leaves a stale draft before notification");
            Check(await logging.CanLeaveAsync(), "a stale owner cannot block leaving before retirement notification");
            client.InvalidateAccessContext();
            await Until(() => logging.Controller.State.Owner is { IsCurrent: true } owner && !ReferenceEquals(owner, loggingOwner) && logging.Controller.State.Loaded);
            Check(!loggingOwner.IsCurrent && logging.Controller.State.DirtyKeys.Count == 0 && logging.Controller.State.Values["opslog.retention_days"] == "7", "logging recaptures and reloads without reviving retired drafts");
            logging.Controller.Set("opslog.retention_days", "99");
            var verificationOwner = logging.Controller.State.Owner!;
            var verificationContext = verificationOwner.Context;
            var verificationLeave = logging.CanLeaveAsync();
            await Task.Delay(100);
            auth.HandleProfileVerificationRequired(new(verificationContext.AuthenticationGeneration, verificationContext.RequestContextGeneration, verificationContext.ProfileId));
            Check(await verificationLeave, "profile verification releases navigation while an unsaved dialog is open");
            await Until(() => logging.Controller.State.Loaded && logging.Controller.State.Owner is { IsCurrent: true } owner && !ReferenceEquals(owner, verificationOwner) && logging.SettingsHealth.DirtyCount == 0);
            Check(verificationOwner.Token.IsCancellationRequested && logging.Controller.State.DirtyKeys.Count == 0 && logging.SettingsHealth.DirtyCount == 0, "profile verification retires the draft and clears unsaved health without reviving edits");
            await CheckLoggingFitsAsync(window, logging, "Logging page", expandAdvanced: true);
            await CaptureSizes(window, frame, "admin-logging-clean"); var days = Find<TextBox>(logging, "LoggingField_opslog.retention_days"); days.Text = "14"; await Task.Delay(100); Check(logging.Controller!.State.DirtyKeys.Contains("opslog.retention_days"), "retention control registers dirty state"); Invoke(Find<Button>(logging, "LoggingAdvanced_server")); await Task.Delay(100); Find<TextBox>(logging, "LoggingField_server.log_quiet").Text = "metadata, scanner"; await Task.Delay(100); Check(logging.Controller.State.ServerAdvancedOpen, "dirty advanced fields remain discoverable"); await Capture(frame, "admin-logging-dirty.png");
            Invoke(Find<Button>(logging, "LoggingSave")); await Until(() => !logging.Controller.State.Saving && logging.Controller.State.DirtyKeys.Count == 0); Check(server.BatchWrites == 1, "Logging saves all dirty values in one batch");
            await Until(() => days.Text == "14" && logging.Controller!.State.DirtyKeys.Count == 0);
            var savedFeedback = Find<ContentControl>(logging, "LogsActionFeedback");
            await Until(() => savedFeedback.Visibility == Visibility.Visible);
            Check(logging.Controller.State.Notice != null, "successful save retains its controller notice");
            await ExpireFeedback(savedFeedback);
            Invoke(Find<Button>(logging, "LoggingAdvanced_server"));
            await Task.Delay(100); // Allow the disclosure's queued render to run.
            Check(savedFeedback.Visibility == Visibility.Collapsed, "toggling Advanced does not replay an expired Saved toast");
            days.Text = "21"; await Until(() => logging.Controller!.State.DirtyKeys.Contains("opslog.retention_days") && logging.Controller.State.Values["opslog.retention_days"] == "21"); var leave = logging.CanLeaveAsync(); await Task.Delay(100); auth.SetCurrentUser(new UserInfo { Id = "1", Username = "synthetic-admin", Role = "user" }); Check(await leave, "authority retirement releases unsaved navigation without accepting the retired draft"); await Task.Delay(100); Check(logging.Controller.State.Values.Count == 0, "admin loss clears every sensitive draft");
            await Capture(frame, "admin-logging-retired.png");
            auth.SetCurrentUser(new UserInfo { Id = "1", Username = "synthetic-admin", Role = "admin" });
            foreach (var route in new[] { AdminRoute.ServerLog, AdminRoute.ClientDiagnostics, AdminRoute.LoggingSettings })
            {
                frame.Navigate(typeof(AdminShellPage), new AdminRouteRequest(route));
                await Task.Delay(400);
                if (route == AdminRoute.LoggingSettings)
                {
                    var clean = All(frame).OfType<AdminLoggingSettingsPage>().Single();
                    Check(clean.Controller!.State.DirtyKeys.Count == 0, "fresh Logging values do not become unsaved edits");
                    if (clean.Controller.State.ServerAdvancedOpen) Invoke(Find<Button>(clean, "LoggingAdvanced_server"));
                    if (clean.Controller.State.RetentionAdvancedOpen) Invoke(Find<Button>(clean, "LoggingAdvanced_retention"));
                    await Until(() => !clean.Controller.State.ServerAdvancedOpen && !clean.Controller.State.RetentionAdvancedOpen);
                }
                await CaptureSizes(window, frame, "admin-shell-" + route);
                if (route is AdminRoute.ServerLog or AdminRoute.ClientDiagnostics)
                {
                    var rowName = route == AdminRoute.ServerLog ? Log : SiloPlayer.Core.Services.Admin.LogsText.T("web.admin.diagnostics.row.openLabel", ("id", "ABC123"));
                    Invoke(All(frame).OfType<Button>().Single(button => AutomationProperties.GetName(button) == rowName));
                    await Until(() => All(frame).OfType<FrameworkElement>().Any(item => item.GetType().Name == "LogsDetailSheet" && item.Visibility == Visibility.Visible));
                    await CaptureSizes(window, frame, "admin-shell-" + route + "-detail");
                    Invoke(Find<Button>(frame, "LogsDetailClose"));
                }
                if (route == AdminRoute.LoggingSettings)
                {
                    var expanded = All(frame).OfType<AdminLoggingSettingsPage>().Single();
                    Invoke(Find<Button>(expanded, "LoggingAdvanced_server")); Invoke(Find<Button>(expanded, "LoggingAdvanced_retention"));
                    await Until(() => expanded.Controller!.State.ServerAdvancedOpen && expanded.Controller.State.RetentionAdvancedOpen);
                    await CheckLoggingFitsAsync(window, expanded, "Logging page in the Admin shell", expandAdvanced: false);
                    await CaptureSizes(window, frame, "admin-shell-LoggingSettings-expanded");
                }
            }
            var shell = (AdminShellPage)frame.Content;
            var settingsPage = All(shell).OfType<AdminLoggingSettingsPage>().Single();
            await Until(() => settingsPage.Controller?.State.Values.Count > 0);
            foreach (var verifyProfile in new[] { false, true })
            {
                server.RestartRequired = false;
                if (verifyProfile)
                {
                    var beforeSelection = settingsPage.Controller!.State.Owner;
                    auth.SelectProfile("p1", null, new Profile { Id = "p1", Name = "Primary", IsPrimary = true });
                    await Until(() => settingsPage.Controller.State.Owner is { IsCurrent: true } selectedOwner && !ReferenceEquals(selectedOwner, beforeSelection) && settingsPage.SettingsHealth.Loaded);
                    Check(auth.SelectedProfileId == "p1", "profile-verification probe starts with a selected primary profile");
                }
                var previousOwner = settingsPage.Controller!.State.Owner!;
                if (verifyProfile)
                {
                    var context = previousOwner.Context;
                    auth.HandleProfileVerificationRequired(new(context.AuthenticationGeneration, context.RequestContextGeneration, context.ProfileId));
                }
                else client.InvalidateAccessContext();
                await Until(() => settingsPage.Controller.State.Owner is { IsCurrent: true } owner && !ReferenceEquals(owner, previousOwner) && settingsPage.SettingsHealth is { Loaded: true, RestartRequired: false });
                await Until(() => typeof(AdminShellPage).GetField("_serverStatus", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(shell) != null);
                var statusReads = server.ServerStatusReads;
                server.RestartRequired = true;
                settingsPage.Controller.Set("server.log_level", "debug");
                await Until(() => settingsPage.SettingsHealth.DirtyCount == 1);
                Invoke(Find<Button>(settingsPage, "LoggingSave"));
                await Until(() => settingsPage.SettingsHealth.RestartRequired && server.ServerStatusReads > statusReads);
                Check(ReferenceEquals(settingsPage, All(shell).OfType<AdminLoggingSettingsPage>().Single()), "authority recapture observes restart saves on the same Logging page");
                await Until(() => All(shell).OfType<TextBlock>().Any(text => text.Text == AdminText.T("web.admin.common.restartBanner.title")));
            }
            server.RestartRequired = false;
            Find<TextBox>(settingsPage, "LoggingField_opslog.retention_days").Text = "23";
            await Until(() => shell.RequiresLeaveConfirmation);
            var otherDialog = new ContentDialog { XamlRoot = shell.XamlRoot, Content = "Another admin dialog", CloseButtonText = "Cancel" };
            var otherDialogTask = otherDialog.ShowAsync();
            await Task.Delay(100);
            try
            {
                Check(!await shell.CanLeaveAsync(), "a dialog collision cancels leaving without throwing or discarding edits");
                Check(shell.RequiresLeaveConfirmation, "a dialog collision preserves the Logging draft");
            }
            finally { otherDialog.Hide(); await otherDialogTask; }

            shell.TryOpenSearch();
            FrameworkElement? SearchDialog() => (typeof(AdminShellPage).GetField("_searchOverlay", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(shell) ?? typeof(AdminShellPage).GetField("_searchDialog", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(shell)) as FrameworkElement;
            await Until(() => SearchDialog() != null && All(SearchDialog()!).OfType<Button>().Any(b => AutomationProperties.GetName(b) == "Insights"));
            Invoke(All(SearchDialog()!).OfType<Button>().Single(b => AutomationProperties.GetName(b) == "Insights"));
            ContentDialog? CurrentDialog() => (ContentDialog?)typeof(AdminLoggingSettingsPage).GetField("_dialog", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(settingsPage);
            await Until(() => NativeDialogs.IsRealized(CurrentDialog()));
            Check(CurrentDialog() != null, "search closes before Logging opens its leave confirmation");
            CurrentDialog()?.Hide();
            await Task.Delay(150);
            Check(shell.RequiresLeaveConfirmation, "cancelling a search departure preserves Logging edits");
            shell.Navigate(new AdminRouteRequest(AdminRoute.ServerLog));
            await Until(() => NativeDialogs.IsRealized(CurrentDialog()));
            Check(All(shell).OfType<AdminLoggingSettingsPage>().Any(), "inner navigation waits for dirty Logging confirmation");
            CurrentDialog()!.Hide();
            await Task.Delay(150);
            Check(shell.RequiresLeaveConfirmation, "cancelled navigation preserves Logging draft");
            shell.Navigate(new AdminRouteRequest(AdminRoute.ServerLog));
            await Until(() => NativeDialogs.IsRealized(CurrentDialog()));
            var dialog = CurrentDialog()!;
            await Until(() => All(dialog).OfType<Button>().Any(b => b.Name == "PrimaryButton"));
            Invoke(All(dialog).OfType<Button>().Single(b => b.Name == "PrimaryButton"));
            await Until(() => All(shell).OfType<AdminLogsPage>().Any());
            Check(!shell.RequiresLeaveConfirmation, "discard confirmation completes inner navigation");
            await CheckLoggingConflictAsync(window, frame, server);
            if (Environment.GetEnvironmentVariable("SILO_LOGS_CAPTURE_STATES") == "1")
                await RunStateCoverageAsync(window, frame, server, client, auth, authority);
        }
        finally
        {
            var retired = frame.Content as FrameworkElement;
            frame.Navigate(typeof(Page));
            window.Content = previousContent;
            if (retired != null) await Until(() => !retired.IsLoaded);
            servicesField.SetValue(null, previousServices);
        }
        if (Failures.Count > 0) throw new InvalidOperationException(string.Join("; ", Failures));
        Program.Log("PASS: Admin Monitor Logs native synthetic fixture completed; no live interoperability or parity certification.");
    }
    private static async Task CheckPlaybackSummaryAsync(AdminLogsPage logs, Server server)
    {
        TextBlock? Metric(string key) => All(logs).OfType<StackPanel>().FirstOrDefault(panel => AutomationProperties.GetAutomationId(panel) == "LogsSummary_" + key)?.Children[1] as TextBlock;
        await Until(() => Metric("lastSeen") != null);
        var lastSeen = Metric("lastSeen")!.Text;
        var appSocket = server.LatestSocket;
        var auditCount = Metric("auditLogs");
        server.HoldLogsSnapshot = true;
        Invoke(Find<Button>(logs, "LogsAuditTab"));
        await Until(() => server.LatestSocket != appSocket && Metric("auditLogs") != auditCount && Metric("auditLogs")?.Text == "Count not loaded");
        server.HoldLogsSnapshot = false;
        await server.LatestSocket!.ReplayAuditSnapshotAsync("");
        await Until(() => Metric("auditLogs")?.Text == "0");
        Check(Metric("applicationLogs")?.Text == "1" && Metric("ffmpegLogs")?.Text == "1" && Metric("lastSeen")?.Text == lastSeen,
            "the first switch from a playback link to empty Audit retains Application counts and last seen");

        var playback = Find<TextBox>(logs, "LogsFilter_playback");
        var session = playback.Text;
        playback.Text = "   ";
        await Until(() => logs.Controller!.State.RowsLoaded && Metric("playbackSession") == null);
        Invoke(Find<Button>(logs, "LogsApplicationTab"));
        await Until(() => logs.Controller!.State.AppRows.Count == 1);
        var unfilteredSocket = server.LatestSocket;
        server.HoldLogsSnapshot = true;
        playback.Text = session;
        await Until(() => server.LatestSocket != unfilteredSocket && Metric("applicationLogs")?.Text == "Count not loaded");
        server.HoldLogsSnapshot = false;
        await server.LatestSocket!.ReplayAppSnapshotAsync([]);
        await Until(() => Metric("applicationLogs")?.Text == "0");
        Check(Metric("ffmpegLogs")?.Text == "0" && Metric("auditLogs")?.Text == "Count not loaded",
            "an empty Application snapshot shows zero only for the loaded stream");
    }

    private static async Task CheckLiveRowsAsync(Window window, AdminLogsPage logs, Server server, Socket socket)
    {
        TextBlock? Details() => All(logs).OfType<TextBlock>().SingleOrDefault(text => text.IsTextSelectionEnabled);
        await Until(() => Details() == null);
        window.AppWindow.ResizeClient(new Windows.Graphics.SizeInt32(640, 700));
        logs.UpdateLayout();
        var ffmpeg = Find<Button>(logs, "LogsFilterFFmpeg");
        var metric = (TextBlock)Find<StackPanel>(logs, "LogsSummary_applicationLogs").Children[1];
        Check(ffmpeg.Focus(FocusState.Keyboard), "the playback summary action accepts keyboard focus");
        bool FFmpegFocused() => ReferenceEquals(Find<Button>(logs, "LogsFilterFFmpeg"), ffmpeg) && ReferenceEquals(FocusManager.GetFocusedElement(logs.XamlRoot), ffmpeg);
        await socket.AppendAppAsync(100);
        await Until(() => ((TextBlock)Find<StackPanel>(logs, "LogsSummary_applicationLogs").Children[1]).Text == "2");
        Check(metric.Text == "2" && FFmpegFocused(), "a live append updates the count in place and retains focus on the FFmpeg action");
        Check(((TextBlock)Find<StackPanel>(logs, "LogsSummary_auditLogs").Children[1]).Text == "Count not loaded", "the audit count says it is not loaded, not 0, while only Application logs are open");
        var summaryRows = logs.Controller!.State.AppRows;
        await socket.ReplayAppSnapshotAsync(summaryRows);
        await Until(() => !ReferenceEquals(logs.Controller.State.AppRows, summaryRows));
        await Task.Delay(100);
        Check(FFmpegFocused(), "an identical snapshot retains the focused FFmpeg action");

        for (var id = 101; id < 125; id++) await socket.AppendAppAsync(id);
        ScrollViewer TableScroll() => All(logs).OfType<ScrollViewer>().Single(viewer => viewer.HorizontalScrollMode == ScrollMode.Enabled && viewer.Content is StackPanel);
        Button[] Rows() => All(TableScroll()).OfType<Button>().Where(button => button.Content is Grid).ToArray();
        await Until(() => logs.Controller!.State.AppRows.Count == 26 && Rows().Length == 26);
        var before = Rows();
        var row = before[5];
        var vertical = ((Grid)logs.Content).Children.OfType<ScrollViewer>().Single();
        var horizontal = TableScroll();
        logs.UpdateLayout();
        var rowTop = row.TransformToVisual(logs.MonitorScrollContent).TransformPoint(new(0, 0)).Y;
        Check(row.Focus(FocusState.Keyboard), "the live row accepts keyboard focus before the burst");
        await Task.Delay(100);
        vertical.ChangeView(null, rowTop - 40, null, true);
        horizontal.ChangeView(150, null, null, true);
        await Task.Delay(100);
        Check(vertical.VerticalOffset > 0 && horizontal.HorizontalOffset > 0 && ReferenceEquals(FocusManager.GetFocusedElement(logs.XamlRoot), row),
            $"the live row starts focused with both axes scrolled (x={horizontal.HorizontalOffset:F0}/{horizontal.ScrollableWidth:F0}, y={vertical.VerticalOffset:F0}, focus={row.FocusState})");
        var x = horizontal.HorizontalOffset;
        double ViewportRowY() => row.TransformToVisual(logs.MonitorScrollContent).TransformPoint(new(0, 0)).Y - vertical.VerticalOffset;
        var y = ViewportRowY();

        const int burst = 8;
        for (var id = 125; id < 125 + burst; id++) await socket.AppendAppAsync(id);
        await Until(() => logs.Controller!.State.AppRows.Count == before.Length + burst && Rows().Length == before.Length + burst);
        Check(Rows().Except(before).Count() == burst, "a live burst creates exactly one row container per new log");
        Check(ReferenceEquals(horizontal, TableScroll()) && Math.Abs(TableScroll().HorizontalOffset - x) < 1, "live logs keep their horizontal scroll offset");
        await Until(() => Math.Abs(ViewportRowY() - y) < 1);
        Check(ReferenceEquals(Rows()[burst + 5], row) && Math.Abs(ViewportRowY() - y) < 1, "a live burst keeps the same row at its viewport position");
        Check(ReferenceEquals(FocusManager.GetFocusedElement(logs.XamlRoot), row), "live logs keep keyboard focus on the surviving row");

        var afterBurst = Rows();
        var liveRows = logs.Controller!.State.AppRows;
        await socket.ReplayAppSnapshotAsync(liveRows);
        await Until(() => !ReferenceEquals(logs.Controller.State.AppRows, liveRows));
        await Task.Delay(100);
        Check(afterBurst.SequenceEqual(Rows()) && ReferenceEquals(FocusManager.GetFocusedElement(logs.XamlRoot), row),
            "a replayed live snapshot retains the same rows and keyboard focus");

        var moved = burst + 5;
        var reordered = new[] { liveRows[moved] }.Concat(liveRows.Where((_, index) => index != moved)).ToArray();
        await socket.ReplayAppSnapshotAsync(reordered);
        await Until(() => ReferenceEquals(Rows().FirstOrDefault(), row));
        Check(Rows().SequenceEqual(new[] { row }.Concat(afterBurst.Where(button => !ReferenceEquals(button, row)))) &&
            ReferenceEquals(FocusManager.GetFocusedElement(logs.XamlRoot), row), "reordering a snapshot retains the reordered row and its keyboard focus");

        var beforeReconnect = Rows();
        var selection = logs.Controller.State.Selection;
        var owner = logs.Controller.State.Owner;
        var reconnectX = horizontal.HorizontalOffset;
        var reconnect = Find<Button>(logs, "LogsReconnect");
        server.FailLogsRenewal = true;
        socket.Disconnect();
        await Until(() => logs.Controller.State.Connection == "disconnected" && reconnect.Visibility == Visibility.Visible);
        server.FailLogsRenewal = false;
        server.HoldLogsSnapshot = true;
        Invoke(reconnect);
        await Until(() => logs.Controller.State.Connection == "connecting" && reconnect.Visibility == Visibility.Collapsed && !ReferenceEquals(server.LatestSocket, socket));
        Check(ReferenceEquals(horizontal, TableScroll()) && beforeReconnect.SequenceEqual(Rows()) && Math.Abs(horizontal.HorizontalOffset - reconnectX) < 1,
            "manual Reconnect keeps the table mounted and horizontally scrolled while awaiting a snapshot");
        socket = server.LatestSocket!;
        server.HoldLogsSnapshot = false;
        await socket.ReplayAppSnapshotAsync(reordered);
        await Until(() => logs.Controller.State.Connection == "live");
        await Task.Delay(100);
        Check(logs.Controller.State.Selection == selection && ReferenceEquals(logs.Controller.State.Owner, owner) &&
            ReferenceEquals(horizontal, TableScroll()) && beforeReconnect.SequenceEqual(Rows()) && reconnectX > 0 && Math.Abs(horizontal.HorizontalOffset - reconnectX) < 1,
            "an identical snapshot after Reconnect preserves the owner, selection, table, rows and horizontal scroll");

        var oldRow = Rows()[1];
        Check(All(oldRow).OfType<TextBlock>().Any(text => text.Text == "200"), "the original status cell displays 200");
        Invoke(oldRow);
        await Until(() => Details() != null);
        var close = Find<Button>(logs, "LogsDetailClose");
        Check(Details()!.Text.Contains("\"status\": 200", StringComparison.Ordinal), "the original details display 200");
        Invoke(close);
        await Until(() => Details() == null);

        using var status = JsonDocument.Parse("2e2");
        reordered[1] = reordered[1] with { Attrs = new(reordered[1].Attrs!) { ["status"] = status.RootElement.Clone() } };
        await socket.ReplayAppSnapshotAsync(reordered);
        await Until(() => All(Rows()[1]).OfType<TextBlock>().Any(text => text.Text == "2e2"));
        Check(!ReferenceEquals(Rows()[1], oldRow) && ReferenceEquals(Rows()[0], row), "a changed status spelling updates only its row");
        Invoke(Rows()[1]);
        await Until(() => Details() != null);
        var details = Details()!;
        Check(details.Text.Contains("\"status\": 2e2", StringComparison.Ordinal), "reopened details display the replayed spelling");
        for (var id = 200; id < 300; id++) await socket.AppendAppAsync(id);
        await Until(() => logs.Controller!.State.AppRows is { Count: 100 } entries && entries[0].Id == "299" && Rows().Length == 100);
        Check(!Rows().Intersect(before).Any(), "live logs still evict rows beyond the 100-row limit");
        Check(close.IsLoaded && All(logs).Contains(details), "live logs keep the expanded detail and its selectable text even after eviction");
        Invoke(close);
        await Until(() => Details() == null);
        window.AppWindow.ResizeClient(new Windows.Graphics.SizeInt32(1440, 900));
    }

    private static async Task CheckAuditReplayAsync(AdminLogsPage logs, Socket socket)
    {
        var withoutChanges = AuditEntry[..AuditEntry.IndexOf(",\"changes\"", StringComparison.Ordinal)] + ",\"changes\":null}";
        await socket.ReplayAuditSnapshotAsync(withoutChanges);
        await Until(() => logs.Controller!.State.AuditRows is [{ Changes.Length: 0 }] && !All(logs).OfType<TextBlock>().Any(text => text.Text == "pin: set"));
        TextBlock PathCell() => All(logs).OfType<TextBlock>().Single(text => text.Text == "/api/v2/profiles/synthetic");
        var cell = PathCell();
        var before = logs.Controller!.State.AuditRows;
        await socket.ReplayAuditSnapshotAsync(withoutChanges);
        await Until(() => !ReferenceEquals(logs.Controller.State.AuditRows, before));
        await Task.Delay(100);
        Check(ReferenceEquals(cell, PathCell()), "an audit row with null changes displays and is retained on same-ID replay");
    }

    private static IEnumerable<DependencyObject> All(DependencyObject root) { yield return root; for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++) foreach (var element in All(VisualTreeHelper.GetChild(root, index))) yield return element; }
    private static T Find<T>(DependencyObject root, string id) where T : DependencyObject => All(root).OfType<T>().First(element => AutomationProperties.GetAutomationId(element) == id);
    private static void Invoke(Button button) => ((IInvokeProvider)new ButtonAutomationPeer(button).GetPattern(PatternInterface.Invoke)).Invoke();
    private static async Task Until(Func<bool> condition) { for (var attempt = 0; attempt < 200 && !condition(); attempt++) await Task.Delay(25); Check(condition(), "bounded native state transition completed"); }
    private static async Task ExpireFeedback(ContentControl feedback)
    {
        var timer = (DispatcherTimer)feedback.GetType().GetField("_timer", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(feedback)!;
        var interval = timer.Interval;
        try
        {
            timer.Stop(); timer.Interval = TimeSpan.FromMilliseconds(100); timer.Start();
            await Until(() => feedback.Visibility == Visibility.Collapsed);
        }
        finally { timer.Stop(); timer.Interval = interval; }
    }
    private static void Check(bool condition, string label) { Program.Log((condition ? "PASS: " : "FAIL: ") + label); if (!condition) Failures.Add(label); }
    private static async Task CheckLoggingConflictAsync(Window window, Frame frame, Server server)
    {
        server.LoggingConflictFixture = true;
        foreach (var width in new[] { 1440, 560 })
        {
            window.AppWindow.ResizeClient(new Windows.Graphics.SizeInt32(width, 900));
            await Until(() => frame.ActualWidth == width);
            frame.Navigate(typeof(AdminLoggingSettingsPage), new AdminRouteRequest(AdminRoute.LoggingSettings), PageTransitionHelper.ForPageChange());
            var page = (AdminLoggingSettingsPage)frame.Content;
            await Until(() => page.Controller?.State is { Loaded: true, StatusKnown: true });
            var controller = page.Controller!;
            if (controller.State.ServerAdvancedOpen) Invoke(Find<Button>(page, "LoggingAdvanced_server"));
            if (controller.State.RetentionAdvancedOpen) Invoke(Find<Button>(page, "LoggingAdvanced_retention"));
            var days = Find<TextBox>(page, "LoggingField_opslog.retention_days");
            var level = Find<ComboBox>(page, "LoggingField_server.log_level");
            var conflict = Find<Border>(page, "LoggingConflict");
            var reload = Find<Button>(page, "LoggingReload");
            var save = Find<Button>(page, "LoggingSave");
            StackPanel AdvancedPanel(string name) =>
                (StackPanel)typeof(AdminLoggingSettingsPage).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(page)!;
            var serverAdvanced = AdvancedPanel("_serverAdvanced");
            var retentionAdvanced = AdvancedPanel("_retentionAdvanced");
            Windows.Foundation.Point Position(Control field) => field.TransformToVisual(page.MonitorScrollContent).TransformPoint(default);
            await Until(() => days.Text == "7" && level.ActualWidth > 0 && days.ActualWidth > 0 &&
                serverAdvanced.Visibility == Visibility.Collapsed && retentionAdvanced.Visibility == Visibility.Collapsed);
            page.UpdateLayout();
            var levelPosition = Position(level);
            var daysPosition = Position(days);

            days.Text = "14";
            await Until(() => controller.State.DirtyKeys.Count == 1 && save.IsEnabled);
            Invoke(save);
            await Until(() => controller.State.Conflict && conflict.Visibility == Visibility.Visible && reload.IsEnabled);
            Check(!save.IsEnabled && All(conflict).OfType<TextBlock>().Any(text => text.Text == AdminSettingsForm.ConflictMessage),
                "Logging displays the shared conflict sentence and bars another save");
            await Capture(frame, $"admin-logging-conflict-before-reload-{width}.png");
            Check(Position(level) == levelPosition && Position(days) == daysPosition,
                $"the conflict block leaves both settings regions in place at {width} ({levelPosition} to {Position(level)}, {daysPosition} to {Position(days)})");

            var feedback = Find<ContentControl>(page, "LogsActionFeedback");
            server.FailLoggingReload = true;
            Invoke(reload);
            await Until(() => controller.State is { ReloadError: not null, Reloading: false } && reload.IsEnabled && feedback.Visibility == Visibility.Visible);
            Check(days.Text == "14" && conflict.Visibility == Visibility.Visible && !save.IsEnabled, "failed reload retains the draft and conflict block");
            await ExpireFeedback(feedback);
            Invoke(reload);
            await Until(() => feedback.Visibility == Visibility.Visible && reload.IsEnabled);
            Check(controller.State.ReloadError != null && feedback.Visibility == Visibility.Visible, "an identical retry failure shows fresh feedback after expiry");

            server.FailLoggingReload = false;
            server.LoggingRetentionDays = 9;
            server.LoggingStatusGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Invoke(reload);
            await Until(() => controller.State.Reloading && !reload.IsEnabled);
            Check(!days.IsEnabled && !level.IsEnabled, "Logging fields cannot accept edits during conflict reload");
            server.LoggingStatusGate.SetResult(); server.LoggingStatusGate = null;
            await Until(() => controller.State is { Conflict: false, Reloading: false } && conflict.Visibility == Visibility.Collapsed && days.Text == "9" && days.IsEnabled);
            Check(controller.State.DirtyKeys.Count == 0 && VisualTreeHelper.GetOpenPopupsForXamlRoot(frame.XamlRoot).Count == 0,
                "a changed Logging setting drops every draft without a dialog");
            await ExpireFeedback(feedback);
            await Capture(frame, $"admin-logging-conflict-after-reload-{width}.png");
            Check(Position(level) == levelPosition && Position(days) == daysPosition,
                $"reload updates the fields in place at {width} ({levelPosition} to {Position(level)}, {daysPosition} to {Position(days)})");
            server.LoggingRetentionDays = 7;
        }
        server.LoggingConflictFixture = false;
        window.AppWindow.ResizeClient(new Windows.Graphics.SizeInt32(1440, 900));
        await Until(() => frame.ActualWidth == 1440);
    }

    /// <summary>The four widths the parity record compares (1440, 1024, 800, 560 device-independent pixels), then back to 1440.</summary>
    private static async Task CaptureFour(Window window, FrameworkElement element, string name)
    {
        foreach (var width in new[] { 1440, 1024, 800, 560 })
        {
            window.AppWindow.ResizeClient(new Windows.Graphics.SizeInt32(width, 900)); await Task.Delay(300);
            await Capture(element, $"{name}-{width}.png");
        }
        window.AppWindow.ResizeClient(new Windows.Graphics.SizeInt32(1440, 900)); await Task.Delay(300);
    }
    private static async Task CaptureSizes(Window window, FrameworkElement element, string prefix)
    {
        foreach (var (width, height) in (prefix.StartsWith("admin-shell", StringComparison.Ordinal) ? new[] { (1440, 900), (1280, 800), (1024, 768), (1023, 768), (800, 900), (640, 900), (639, 900), (560, 900) } : new[] { (1440, 900), (1280, 800), (1024, 768), (1023, 768), (800, 900), (560, 900) }))
        {
            window.AppWindow.ResizeClient(new Windows.Graphics.SizeInt32(width, height)); await Task.Delay(200);
            if (prefix == "admin-shell-ClientDiagnostics")
            {
                var user = Find<TextBox>(element, "DiagnosticsFilter_user");
                Check(All((DependencyObject)user.Parent).OfType<TextBlock>().Any(t => t.Text == "USER"), $"{width}px Diagnostics User label resolves correctly");
                Check(user.PlaceholderText == "Any", "Diagnostics User placeholder matches reference");
                Check(AutomationProperties.GetName(user) == LogsText.T("web.admin.diagnostics.filters.user"), "Diagnostics User accessible name describes the field, not its placeholder");
                Check(AutomationProperties.GetName(Find<TextBox>(element, "DiagnosticsFilter_short")) == LogsText.T("web.admin.diagnostics.filters.shortId"), "Diagnostics Short ID retains its accessible field name");
                Check(!Find<Button>(element, "DiagnosticsClear").IsEnabled, "Diagnostics Clear is disabled without applied filters");
                if (width == 1440)
                {
                    var platform = Find<ComboBox>(element, "web.admin.diagnostics.filters.platform");
                    var reportType = Find<ComboBox>(element, "web.admin.diagnostics.filters.reportType");
                    var from = Find<Button>(element, "DiagnosticsFrom");
                    Check(Math.Abs(platform.ActualWidth - from.ActualWidth) < 2 && Math.Abs(platform.ActualWidth - reportType.ActualWidth) < 2, "Diagnostics flex fields share width when all minimum widths fit");
                }
                if (width == 800)
                {
                    var subtitle = All(element).OfType<TextBlock>().Single(t => t.Text == SiloPlayer.Core.Services.Admin.LogsText.T("web.admin.diagnostics.page.subtitle"));
                    Check(subtitle.ActualHeight <= 25, "800px Diagnostics header wraps actions instead of squeezing subtitle");
                }
            }
            if (prefix == "admin-shell-ServerLog" && width == 800)
            {
                var message = All(element).OfType<TextBlock>().Single(t => t.Text == Log);
                var natural = new TextBlock { Text = Log, FontFamily = message.FontFamily, FontSize = message.FontSize };
                natural.Measure(new Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity));
                Check(message.ActualWidth >= natural.DesiredSize.Width - 2, "800px log message fits as in the reference table");
            }
            if (prefix == "admin-shell-ClientDiagnostics-detail" && width == 800)
            {
                var download = Find<Button>(element, "DiagnosticsDownload");
                var glyph = All(download).OfType<Microsoft.UI.Xaml.Shapes.Path>().Single();
                Check(glyph.Stroke is SolidColorBrush actual && actual.Color == ((SolidColorBrush)Application.Current.Resources["AccentForegroundBrush"]).Color,
                    "primary download icon uses the contrasting primary foreground");
            }
            if (prefix.EndsWith("-detail", StringComparison.Ordinal))
            {
                var overlay = All(element).OfType<FrameworkElement>().Single(item => item.GetType().Name == "LogsDetailSheet" && item.Visibility == Visibility.Visible);
                var origin = overlay.TransformToVisual(element).TransformPoint(new Windows.Foundation.Point(0, 0));
                Check(Math.Abs(origin.X) < 1 && Math.Abs(origin.Y) < 1 && Math.Abs(overlay.ActualWidth - element.ActualWidth) < 1, $"{width}px details dim the whole Admin shell");
            }
            await Capture(element, prefix + "-" + width + "x" + height + ".png");
        }
    }
    private static async Task<bool> Capture(FrameworkElement element, string name, bool allowUnavailableCalendar = false)
    {
        element.UpdateLayout(); await Task.Delay(100);
        // Reported only when found (this runs for every capture): a pill drawn as an oval with pointed ends, such as the Logging settings save bar was.
        if (CornerShapeChecks.OvalCorners(element) is { Count: > 0 } ovals) Check(false, $"{name}: no element is drawn with oval corners ({string.Join("; ", ovals.Take(6))})");
        var bitmap = new RenderTargetBitmap(); await bitmap.RenderAsync(element);
        if ((bitmap.PixelWidth == 0 || bitmap.PixelHeight == 0) && allowUnavailableCalendar && All(element).OfType<CalendarView>().FirstOrDefault() is { } calendar)
        {
            Program.Log($"GAP: {name}: popup RenderTargetBitmap is {bitmap.PixelWidth}x{bitmap.PixelHeight}; probing CalendarView content ({calendar.ActualWidth}x{calendar.ActualHeight}, loaded={calendar.IsLoaded})");
            await bitmap.RenderAsync(calendar);
            if (bitmap.PixelWidth == 0 || bitmap.PixelHeight == 0)
            {
                Program.Log($"GAP: {name}: native calendar popup pixels unavailable in the offscreen RenderTargetBitmap fixture; functional calendar assertions are separate.");
                await File.WriteAllTextAsync(Path.Combine(Program.ResultDirectory, name + ".unavailable.json"), System.Text.Json.JsonSerializer.Serialize(new { name, reason = "Offscreen native CalendarView renders zero pixels", calendar.ActualWidth, calendar.ActualHeight, calendar.IsLoaded }));
                return false;
            }
            await File.WriteAllTextAsync(Path.Combine(Program.ResultDirectory, name + ".capture.json"), System.Text.Json.JsonSerializer.Serialize(new { scope = "CalendarView only; popup root produced zero pixels", calendar.ActualWidth, calendar.ActualHeight }));
            element = calendar; // This image is only the CalendarView, not the entire popup.
        }
        Check(bitmap.PixelWidth > 0 && bitmap.PixelHeight > 0, name + " rendered"); var folder = await StorageFolder.GetFolderFromPathAsync(Path.GetFullPath(Program.ResultDirectory)); var file = await folder.CreateFileAsync(name, CreationCollisionOption.ReplaceExisting); using var output = await file.OpenAsync(FileAccessMode.ReadWrite); var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, output); encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied, (uint)bitmap.PixelWidth, (uint)bitmap.PixelHeight, 96, 96, (await bitmap.GetPixelsAsync()).ToArray()); await encoder.FlushAsync();
        var textGeometry = new List<object>();
        foreach (var text in All(element).OfType<TextBlock>().Where(text => text.ActualWidth > 0 && text.ActualHeight > 0))
        {
            try
            {
                var origin = text.TransformToVisual(element).TransformPoint(new Windows.Foundation.Point(0, 0));
                textGeometry.Add(new { text.Text, Rect = new[] { origin.X, origin.Y, text.ActualWidth, text.ActualHeight }, text.FontSize, Weight = text.FontWeight.Weight, text.LineHeight, Family = text.FontFamily.Source });
            }
            catch (System.Runtime.InteropServices.COMException) { }
        }
        await File.WriteAllTextAsync(Path.Combine(Program.ResultDirectory, Path.ChangeExtension(name, ".json")), System.Text.Json.JsonSerializer.Serialize(textGeometry));
        return true;
    }
    private sealed class IdleRealtime : IAdminRealtimeChannel
    {
        public System.Net.WebSockets.WebSocketState CurrentState => System.Net.WebSockets.WebSocketState.Open;
        public event Action<string, System.Text.Json.JsonElement>? SnapshotReceived { add { } remove { } }
        public event Action<string, string, System.Text.Json.JsonElement>? EventReceived { add { } remove { } }
        public event Action<System.Net.WebSockets.WebSocketState>? StateChanged { add { } remove { } }
        public IDisposable Subscribe(params string[] channels) => new Lease();
        public bool TryGetLatestSnapshot(string channel, out System.Text.Json.JsonElement snapshot) { snapshot = default; return false; }
        private sealed class Lease : IDisposable { public void Dispose() { } }
    }
    /// <summary>A synthetic variable name as long as the pinned server allows (128 plain characters), so the note has to wrap at every width.</summary>
    private static readonly string ManagedVariable = "SILO_FIXTURE_VALUE_" + string.Concat(Enumerable.Repeat("LONG_NAME_", 10)) + "END";
    private sealed class Server : HttpMessageHandler
    {
        public string Mode = "populated";
        public bool Receiving;
        public int BatchWrites;
        public bool LoggingConflictFixture, FailLoggingReload;
        public TaskCompletionSource? LoggingStatusGate;
        public int LoggingRetentionDays = 7;
        public bool RestartRequired;
        /// <summary>The environment sets the log level (named by <see cref="ManagedVariable"/>); false answers the status like a server that has no such route.</summary>
        public bool ManagedLogLevel;
        public string? LastPut;
        public int ServerStatusReads;
        public ReferenceData? Reference;
        public Socket? LatestSocket;
        public bool FailLogsRenewal;
        public bool HoldLogsSnapshot;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (Reference != null) return await Reference.SendAsync(request, cancellationToken);
            if (Mode == "loading") await Task.Delay(Timeout.Infinite, cancellationToken);
            if (Mode == "error") return Json("{}", HttpStatusCode.ServiceUnavailable);
            var path = request.RequestUri!.AbsolutePath;
            if (FailLogsRenewal && path == "/api/v2/admin/logs/ws-ticket") return Json("{}", HttpStatusCode.BadRequest);
            if (LoggingConflictFixture && path == "/api/v2/admin/settings" && request.Method == HttpMethod.Put)
                return Json("{}", HttpStatusCode.PreconditionFailed);
            if (FailLoggingReload && path == "/api/v2/admin/settings/effective")
                return Json("{}", HttpStatusCode.ServiceUnavailable);
            if (LoggingStatusGate is { } gate && path == "/api/v2/admin/settings/sensitive-status") await gate.Task;
            if (request.Method == HttpMethod.Put) { BatchWrites++; LastPut = request.Content == null ? "" : await request.Content.ReadAsStringAsync(cancellationToken); var result = Json(RestartRequired ? "{\"values\":{\"server.log_level\":\"debug\"},\"restart_required\":true}" : "{\"values\":{\"opslog.retention_days\":\"14\",\"server.log_quiet\":\"metadata, scanner\"},\"restart_required\":false}"); result.Headers.ETag = new("\"two\""); return result; }
            if (path == "/api/v2/admin/server/status") { ServerStatusReads++; return Json(RestartRequired ? "{\"restart_required\":true,\"restart_mark_count\":1}" : "{\"restart_required\":false,\"restart_mark_count\":0}"); }
            var body = path switch
            {
                "/api/v2/admin/logs/ws-ticket" => "{\"ticket\":\"" + new string('c', 43) + "\",\"expires_in\":30,\"max_connection_seconds\":300,\"protocol\":\"silo.admin-logs.v2\"}",
                "/api/v2/admin/logs/app" => "{\"items\":[" + (Mode == "empty" ? "" : AppEntry) + "],\"page\":{\"has_more\":false}}",
                "/api/v2/diagnostics/capabilities" => "{\"status\":\"storage_unavailable\",\"state\":\"enabled\",\"allowed\":true,\"retention_days\":14,\"max_bundle_bytes\":1048576}",
                "/api/v2/admin/diagnostics/reports" => "{\"items\":[" + (Mode == "empty" ? "" : Report) + "],\"page\":{\"has_more\":false}}",
                "/api/v2/admin/diagnostics/reports/report-1" => Report[..^1].Replace("\"ready\"", Receiving ? "\"receiving\"" : "\"ready\"") + ",\"manifest\":{\"device_summary\":{\"manufacturer\":\"Synthetic\",\"model\":\"Device\",\"os\":\"Android 16\",\"form_factor\":\"tv\"},\"future_extension\":{\"retained\":true}}}",
                "/api/v2/admin/settings/effective" => "{\"server.log_level\":\"info\",\"server.log_quiet\":\"\",\"opslog.retention_days\":\"" + LoggingRetentionDays + "\",\"opslog.max_size_mb\":\"1024\",\"opslog.max_rows\":\"1000000\",\"policy.decision_log_retention_days\":\"7\",\"policy.decision_log_verbosity\":\"digest\"}",
                "/api/v2/admin/settings/restart-keys" => "{\"keys\":[],\"prefixes\":[]}",
                "/api/v2/admin/settings/sensitive-status" when ManagedLogLevel => "{\"configured\":[],\"managed_by_env\":[\"server.log_level\"],\"managed_by_env_vars\":{\"server.log_level\":\"" + ManagedVariable + "\"}}",
                "/api/v2/admin/settings/sensitive-status" when LoggingConflictFixture => "{\"configured\":[],\"managed_by_env\":[]}",
                _ => "{}"
            };
            var response = Json(body); if (path.EndsWith("/effective")) response.Headers.ETag = new(LoggingRetentionDays == 7 ? "\"one\"" : "\"two\""); return response;
        }
        private static HttpResponseMessage Json(string body, HttpStatusCode status = HttpStatusCode.OK) => new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    }
    private sealed class Socket(Server server) : ILogsSocket
    {
        private readonly Channel<string> _frames = Channel.CreateBounded<string>(8);
        private readonly CancellationTokenSource _abort = new();
        public bool Aborted;
        public Task ConnectAsync(Uri address, IReadOnlyList<string> protocols, CancellationToken ct) { var stream = address.Query.Contains("stream=audit") ? "audit" : "app"; if (server.Reference?.HoldSocket != true && !server.HoldLogsSnapshot) _frames.Writer.TryWrite(server.Reference?.Snapshot(stream) ?? "{\"type\":\"snapshot\",\"stream\":\"" + stream + "\",\"entries\":[" + (server.Mode == "empty" ? "" : stream == "audit" ? AuditEntry : AppEntry) + "]}"); server.LatestSocket = this; return Task.CompletedTask; }
        public void Disconnect() => _frames.Writer.TryComplete();
        public ValueTask AppendAppAsync(int id) => _frames.Writer.WriteAsync(
            "{\"type\":\"append\",\"stream\":\"app\",\"entry\":" +
            AppEntry.Replace("\"41\"", "\"" + id + "\"").Replace(Log, Log + " " + new string('x', 100)) + "}", _abort.Token);
        public ValueTask ReplayAppSnapshotAsync(IReadOnlyList<LogsOperationalEntry> entries) =>
            _frames.Writer.WriteAsync(JsonSerializer.Serialize(new { type = "snapshot", stream = "app", entries },
                new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower }), _abort.Token);
        public ValueTask ReplayAuditSnapshotAsync(string entry) =>
            _frames.Writer.WriteAsync("{\"type\":\"snapshot\",\"stream\":\"audit\",\"entries\":[" + entry + "]}", _abort.Token);
        public async Task<string?> ReceiveAsync(CancellationToken ct) { using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _abort.Token); return await _frames.Reader.WaitToReadAsync(linked.Token) ? await _frames.Reader.ReadAsync(linked.Token) : null; }
        public void Abort() { Aborted = true; _abort.Cancel(); }
        public void Dispose() { Aborted = true; _abort.Cancel(); }
    }
}
