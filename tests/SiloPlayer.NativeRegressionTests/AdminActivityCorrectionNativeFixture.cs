using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using System.Runtime.InteropServices;
using SiloPlayer.Core.Services.Admin;
using SiloPlayer.Views.Admin;

internal static partial class AdminMonitorShellNativeFixture
{
    // Ported deliberately from the stopped writer's test-only candidate. These
    // assertions run through the registered shell/Frame, against production DLLs.
    private static async Task ActivityCorrectionAsync(Window window, Server server, ServerActivityStore store, AdminLivePositionFixtureClock clock)
    {
        MonitorSourceProof.Verify();
        var rateTrack = typeof(AdminActivityPage).GetMethod("RateTrack", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!;
        foreach (var share in new[] { 0d, 0.5, 1, 1.5 })
        {
            var track = (Grid)rateTrack.Invoke(null, [share, Microsoft.UI.Colors.Blue, 4d])!;
            var filled = track.ColumnDefinitions[0].Width;
            var remaining = track.ColumnDefinitions[1].Width;
            var expected = Math.Min(share, 1);
            Check(filled.IsStar && filled.Value == expected && remaining.IsStar && remaining.Value == 1 - expected,
                $"rate track initializes both star widths for share {share}");
        }
        server.SessionCount = 3;
        await store.RefreshSessionsAsync();
        var frame = new Frame { Background = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["AppBackgroundBrush"] };
        window.Content = frame;
        frame.Navigate(typeof(AdminShellPage), new AdminRouteRequest(AdminRoute.Insights));
        var shell = (AdminShellPage)frame.Content;
        var inner = (Frame)Field(shell, "_frame")!;
        var insights = (AdminInsightsPage)inner.Content;
        var page = LiveTab(inner);
        var scroller = (ScrollViewer)Field(insights, "_scroll")!;
        UseActivityTable(page);
        await Until(() => page.RenderedSessionIds.Count == 3);
        Check(page.RenderedSessionIds.Count == 3, "correction fixture loaded real Activity rows");
        foreach (var width in new[] { 1800, 1600, 1440, 1120, 800 })
        {
            window.AppWindow.ResizeClient(new Windows.Graphics.SizeInt32(width, 1000));
            await Task.Delay(250);
            var table = (StackPanel)Field(page, "_tableHost")!;
            table.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = false });
            await Task.Delay(100);
            Program.Log($"TRACE correction width={width} table={table.ActualWidth} wide={page.IsWideTable} scale={frame.XamlRoot.RasterizationScale}");
            var actions = Descendants(table).OfType<Button>().Where(button => AutomationProperties.GetName(button) == AdminText.T("web.admin.sessions.playback.menu.ariaLabel")).ToArray();
            Check(actions.Length == page.RenderedSessionIds.Count, $"{width}: each session has its canonical actions menu");
            Check(!Descendants(table).OfType<Button>().Any(button => AutomationProperties.GetName(button) == AdminText.T("web.admin.sessions.playback.action.terminate")), $"{width}: no inline destructive Terminate shortcut");
            Check(actions.All(button => button.Flyout is MenuFlyout menu && menu.Items.OfType<MenuFlyoutItem>().Count(item => item.Text == AdminText.T("web.admin.sessions.playback.action.terminate")) == 1), $"{width}: Terminate is reachable once through each actions menu");
            foreach (var text in Descendants(table).OfType<TextBlock>().Where(t => t.ActualWidth > 0 && t.ActualHeight > 0))
                Check(text.ActualHeight + 0.1 >= text.FontSize, $"{width}: {text.Text} has full text line height ({text.ActualHeight:0.0}/{text.FontSize:0.0})");
            await CaptureAsync(frame, $"activity-correction-{width}.png");
            if (page.IsWideTable)
                Check(Descendants(table).OfType<TextBlock>().Any(t => t.Text == "BITRATE" || t.Text == "Bitrate"), $"{width}: current Activity has Bitrate column");
            else CheckCompactBitrate(table, width);
            Check(Descendants(table).OfType<TextBlock>().Any(t => t.Text == "Video codec not supported"), $"{width}: server adaptation reason is visible");
            Check(!Descendants(table).OfType<TextBlock>().Any(t => t.Text.StartsWith("Maximum bitrate setting", StringComparison.Ordinal)), $"{width}: later reasons stay in the collapsed details");
            var more = Descendants(table).OfType<Button>().FirstOrDefault(b => AutomationProperties.GetName(b).Contains("more reason", StringComparison.OrdinalIgnoreCase));
            Check(more != null, $"{width}: additional reasons have a keyboard reachable details control");
            if (more != null)
            {
                Check(more.Focus(FocusState.Keyboard), $"{width}: more reasons accepts keyboard focus");
                var focusId = AutomationProperties.GetAutomationId(more);
                Invoke(more);
                await Task.Delay(100);
                Check(Microsoft.UI.Xaml.Input.FocusManager.GetFocusedElement(frame.XamlRoot) is Button focused && AutomationProperties.GetAutomationId(focused) == focusId,
                    $"{width}: expanding reasons preserves the keyboard target");
                Check(Descendants(table).OfType<TextBlock>().Any(t => t.Text.StartsWith("Maximum bitrate setting", StringComparison.Ordinal)), $"{width}: expanded panel shows all known reasons");
                Check(!Descendants(table).OfType<TextBlock>().Any(t => t.Text.Contains("future_reason")), $"{width}: unknown reason is omitted like WebUI");
                foreach (var label in new[] { "Source", "Delivered", "Client", "Session" })
                    Check(Descendants(table).OfType<TextBlock>().Any(t => string.Equals(t.Text, label, StringComparison.OrdinalIgnoreCase)), $"{width}: expanded panel includes {label}");
                foreach (var text in Descendants(table).OfType<TextBlock>().Where(t => t.ActualWidth > 0 && t.ActualHeight > 0))
                    Check(text.ActualHeight + 0.1 >= text.FontSize, $"{width}: expanded {text.Text} has full text line height");
                await CaptureAsync(frame, $"activity-correction-reasons-{width}.png");
                var details = Descendants(table).OfType<Button>().FirstOrDefault(b => AutomationProperties.GetName(b) == AdminText.T("web.admin.activity.row.details") && AutomationProperties.GetItemStatus(b) == "expanded");
                if (details != null) Invoke(details);
                await Task.Delay(80);
            }
            scroller.ChangeView(null, 0, null, true);
        }
        server.UniformRoutes = true;
        await store.RefreshSessionsAsync();
        foreach (var width in new[] { 1312, 1311 })
        {
            window.AppWindow.ResizeClient(new(width, 1000));
            await Task.Delay(200);
            Check(page.IsWideTable == (width == 1312), $"{width}: uniform routes use the 62rem container boundary");
            if (page.IsWideTable) Check(!Descendants((StackPanel)Field(page, "_tableHost")!).OfType<TextBlock>().Any(t => t.Text == "Route"), "uniform server routes omit the redundant column");
            else CheckCompactBitrate((StackPanel)Field(page, "_tableHost")!, width);
        }
        // Official #5605: every stream on the same transcode node still shows the Route column, since the node is worth naming.
        server.SameTranscodeNode = true;
        await store.RefreshSessionsAsync();
        window.AppWindow.ResizeClient(new(1800, 1000));
        await Task.Delay(250);
        var sameNodeTable = (StackPanel)Field(page, "_tableHost")!;
        Check(page.IsWideTable && Descendants(sameNodeTable).OfType<TextBlock>().Any(t => string.Equals(t.Text, "Route", StringComparison.OrdinalIgnoreCase) && t.ActualWidth > 0)
            && Descendants(sameNodeTable).OfType<TextBlock>().Any(t => t.Text.EndsWith("· gpu-1", StringComparison.Ordinal) && t.ActualWidth > 0),
            "streams that all transcode on one node keep the Route column and name the node");
        await CaptureAsync(frame, "activity-route-same-node-1800.png");
        server.SameTranscodeNode = false;
        await store.RefreshSessionsAsync();

        // Official #6691 and #6856: a client that names itself shows its build, and a Silo Direct stream is marked and can be filtered.
        server.DirectSession = true;
        await store.RefreshSessionsAsync();
        foreach (var width in new[] { 1800, 800 })
        {
            window.AppWindow.ResizeClient(new(width, 1000));
            await Task.Delay(300);
            var live = (StackPanel)Field(page, "_tableHost")!;
            await Until(() => Descendants(live).OfType<TextBlock>().Any(t => t.Text == "Silo for Android TV 1.3.0 (31)" && t.ActualWidth > 0));
            Check(Descendants(live).OfType<TextBlock>().Count(t => t.Text == "Silo Direct" && t.ActualWidth > 0) == 1, $"{width}: the one direct stream is marked Silo Direct");
            live.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = false }); await Task.Delay(150);
            await CaptureAsync(frame, $"activity-silo-direct-{width}.png");
        }
        var filters = (StackPanel)Field(page, "_filterHost")!;
        Button SiloSegment() => Descendants(filters).OfType<Button>().Single(b => Descendants(b).OfType<TextBlock>().Any(t => t.Text == "Silo Direct"));
        Check(AutomationProperties.GetName(SiloSegment()) == "Silo Direct 1", "the Silo Direct segment's name carries its count: " + AutomationProperties.GetName(SiloSegment()));
        Invoke(SiloSegment());
        await Until(() => page.RenderedSessionIds.Count == 1);
        Check(page.RenderedSessionIds.SequenceEqual(["synthetic-1"]), "the Silo Direct segment keeps only the direct stream");
        await CaptureAsync(frame, "activity-silo-direct-filtered-800.png");
        Invoke(SiloSegment());
        await Until(() => page.RenderedSessionIds.Count == 3);
        server.DirectSession = false;
        await store.RefreshSessionsAsync();
        await Task.Delay(200);
        Check(!Descendants(filters).OfType<TextBlock>().Any(t => t.Text == "Silo Direct"), "with no direct stream the segment goes away");
        window.AppWindow.ResizeClient(new(800, 1000));
        await Task.Delay(120);
        var toolbar = (StackPanel)Field(page, "_filterHost")!;
        var lookupButton = Descendants(toolbar).OfType<Button>().Single(b => AutomationProperties.GetName(b) == "IP Lookup");
        Invoke(lookupButton);
        await Until(() => Field(page, "_ipDialog") is ContentDialog { IsLoaded: true });
        var dialog = (ContentDialog)Field(page, "_ipDialog")!;
        var ipBox = (TextBox)Field(page, "_ipBox")!;
        Button LookupSubmit() => Descendants(dialog).OfType<Button>().Single(b => Descendants(b).OfType<TextBlock>().Any(t => t.Text == "Lookup"));
        var submit = LookupSubmit();
        var form = ipBox.Parent;
        var lookup = (AdminActivityIpLookup)Field(page, "_ipLookup")!;
        string? previousUsername = null;
        async Task SubmitLookupAsync(string ip, string username, bool enter)
        {
            server.IpLookupUsername = username;
            ipBox.Text = ip;
            await Until(() => submit.IsEnabled);
            Check(submit.IsEnabled, $"{ip}: IP Lookup becomes enabled after TextChanged");
            if (!submit.IsEnabled) throw new InvalidOperationException("IP Lookup did not enable for the entered address.");
            Check(ipBox.Focus(FocusState.Keyboard), $"{ip}: retained IP input accepts keyboard focus");
            if (enter) SendIpLookupEnter();
            else Invoke(submit);
            await Until(() => lookup.ActiveIp == ip && !lookup.IsLoading && Descendants(dialog).OfType<TextBlock>().Any(t => t.Text == username));
            Check(lookup.ActiveIp == ip && !lookup.IsLoading && Descendants(dialog).OfType<TextBlock>().Any(t => t.Text == username), $"{ip}: {(enter ? "Enter" : "Lookup")} updates the real bounded lookup results");
            Check(previousUsername == null || !Descendants(dialog).OfType<TextBlock>().Any(t => t.Text == previousUsername), $"{ip}: prior IP result is replaced");
            Check(ReferenceEquals(Field(page, "_ipDialog"), dialog) && dialog.IsLoaded, $"{ip}: the same IP Lookup dialog stays open");
            Check(ReferenceEquals(Field(page, "_ipBox"), ipBox) && Descendants(dialog).Contains(ipBox) && ipBox.IsLoaded && ReferenceEquals(ipBox.Parent, form), $"{ip}: the same TextBox stays mounted");
            Check(ReferenceEquals(LookupSubmit(), submit) && ReferenceEquals(Field(page, "_ipSubmit"), submit) && submit.IsLoaded && ReferenceEquals(submit.Parent, form), $"{ip}: the same Lookup Button stays mounted");
            Check(ReferenceEquals(Microsoft.UI.Xaml.Input.FocusManager.GetFocusedElement(dialog.XamlRoot), ipBox), $"{ip}: lookup rendering retains active input focus");
            previousUsername = username;
        }
        await SubmitLookupAsync("203.0.113.11", "synthetic-viewer", enter: false);
        await SubmitLookupAsync("203.0.113.12", "synthetic-second-viewer", enter: false);
        await SubmitLookupAsync("203.0.113.13", "synthetic-keyboard-viewer", enter: true);
        await CaptureAsync(dialog, "activity-ip-lookup-800.png");
        dialog.Hide();
        await Until(() => Field(page, "_ipDialog") == null);
        Check(((TextBox)Field(page, "_ipBox")!).Text.Length == 0, "closing IP Lookup clears its draft");
        await VerifyLivePositionsAsync(window, frame, insights, page, server, store, clock);
    }

    private static async Task VerifyLivePositionsAsync(Window window, Frame frame, AdminInsightsPage insights, AdminActivityPage page,
        Server server, ServerActivityStore store, AdminLivePositionFixtureClock clock)
    {
        var observedAt = clock.Now.AddSeconds(-10).ToString("O");
        var startedAt = DateTimeOffset.UtcNow.AddMinutes(-5).ToString("O");
        string Row(string id, string title, int position, int duration, bool paused, bool observed)
        {
            var time = observed ? $",\"position_updated_at\":\"{observedAt}\"" : "";
            return $$"""{"session_id":"{{id}}","user_id":"7","username":"viewer","profile_id":"p1","media_file_id":"42","requested_media_file_id":"42","media_title":"{{title}}","media_type":"movie","play_method":"direct","file_duration":{{duration}},"position_seconds":{{position}},"is_paused":{{(paused ? "true" : "false")}},"started_at":"{{startedAt}}"{{time}} }""";
        }
        var pausedRow = Row("paused", "Paused feature", 120, 600, true, true);
        var legacyRow = Row("legacy", "Older server feature", 180, 600, false, false);
        server.LivePositionRows = string.Join(",", Row("live", "Live feature", 100, 600, false, true), pausedRow, legacyRow,
            Row("short", "Short feature", 295, 300, false, true));
        try
        {
            await store.RefreshSessionsAsync();
            await Until(() => page.RenderedSessionIds.Count == 4 && AdminLivePositionFixtureClock.IsRunning(page));
            var table = (StackPanel)Field(page, "_tableHost")!;
            TextBlock? Label(string text) => Descendants(table).OfType<TextBlock>().FirstOrDefault(block => block.Text == text);
            var tableLabel = Label("1:50 / 10:00");
            Check(tableLabel != null && Label("2:00 / 10:00") != null && Label("3:00 / 10:00") != null && Label("5:00 / 5:00") != null,
                "Live Activity rows show the estimate, paused and legacy positions, and duration cap");
            clock.Now = clock.Now.AddSeconds(1);
            AdminLivePositionFixtureClock.Tick(page);
            Check(tableLabel != null && ReferenceEquals(tableLabel, Label("1:51 / 10:00")), "the Live Activity tick updates the mounted row label");
            foreach (var width in new[] { 1440, 800 })
            {
                window.AppWindow.ResizeClient(new(width, 1000));
                await Task.Delay(250);
                table.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = false });
                await CaptureAsync(frame, $"activity-live-position-rows-{width}.png");
            }

            typeof(AdminActivityPage).GetMethod("ChooseLayout", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                .Invoke(page, [AdminActivityLayout.Cards]);
            Grid? Edge(string id) => Descendants(table).OfType<Grid>().FirstOrDefault(grid =>
                AutomationProperties.GetAutomationId(grid) == $"AdminActivityCard:{id}:Progress");
            await Until(() => AdminLivePositionFixtureClock.Tracks(page, Edge("live")) &&
                AdminLivePositionFixtureClock.Tracks(page, Label("1:51 / 10:00")?.Parent));
            double Share(Grid? grid) => grid?.ColumnDefinitions[0].Width.Value ?? -1;
            var edge = Edge("live");
            var cardLabel = Label("1:51 / 10:00");
            Check(Math.Abs(Share(edge) - 111d / 600) < 0.0001 && Share(Edge("short")) == 1,
                "Live Activity card bars use the estimate and duration cap");
            clock.Now = clock.Now.AddMinutes(5);
            AdminLivePositionFixtureClock.Tick(page);
            var liveShare = Share(edge);
            var pausedShare = Share(Edge("paused"));
            var legacyShare = Share(Edge("legacy"));
            Check(edge != null && ReferenceEquals(edge, Edge("live")) && Math.Abs(liveShare - 160d / 600) < 0.0001 &&
                cardLabel != null && ReferenceEquals(cardLabel, Label("2:40 / 10:00")),
                $"the same card bar and label stop at 60 seconds (live fraction {liveShare:R})");
            Check(Math.Abs(pausedShare - 0.2) < 0.0001 && Math.Abs(legacyShare - 0.3) < 0.0001,
                $"paused and legacy card bars stay fixed (fractions {pausedShare:R} and {legacyShare:R})");
            foreach (var width in new[] { 1440, 800 })
            {
                window.AppWindow.ResizeClient(new(width, 1000));
                await Task.Delay(250);
                table.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = false });
                await CaptureAsync(frame, $"activity-live-position-cards-{width}.png");
            }

            server.LivePositionRows = pausedRow + "," + legacyRow;
            await store.RefreshSessionsAsync();
            await Until(() => page.RenderedSessionIds.Count == 2 && !AdminLivePositionFixtureClock.IsRunning(page));
            Check(!AdminLivePositionFixtureClock.IsRunning(page), "Live Activity stops ticking when no shown session qualifies");

            server.LivePositionRows += "," + Row("live", "Live feature", 100, 600, false, true);
            await store.RefreshSessionsAsync();
            await Until(() => AdminLivePositionFixtureClock.IsRunning(page));
            typeof(AdminInsightsPage).GetMethod("SuspendMonitor", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                .Invoke(insights, [false]);
            Check(!AdminLivePositionFixtureClock.IsRunning(page), "suspending Insights stops the Live Activity clock");
        }
        finally
        {
            server.LivePositionRows = null;
            clock.Now = AdminLivePositionFixtureClock.Start;
        }
    }

    // The synthetic sessions deliver 16000 and 3500 kbps; collapsed stacked cards must show each reading.
    private static void CheckCompactBitrate(StackPanel table, int width)
    {
        Check(!Descendants(table).OfType<Button>().Any(b => AutomationProperties.GetName(b) == AdminText.T("web.admin.activity.row.details") && AutomationProperties.GetItemStatus(b) == "expanded"),
            $"{width}: compact bitrate is read with every session's details collapsed");
        foreach (var kbps in new long[] { 16000, 3500 })
            Check(Descendants(table).OfType<TextBlock>().Any(t => t.Text == AdminActivityPresentation.FormatSessionBitrate(kbps)),
                $"{width}: collapsed stacked card shows its measured {kbps} kbps bitrate");
    }

    private static void SendIpLookupEnter()
    {
        var target = GetFocus();
        GetWindowThreadProcessId(target, out var process);
        if (target == 0 || process != (uint)Environment.ProcessId) throw new InvalidOperationException("IP Lookup key target is not an owned focused HWND.");
        if (!PostMessage(target, 0x0100, 0x0D, 1) || !PostMessage(target, 0x0101, 0x0D, unchecked((nint)0xC0000001u)))
            throw new InvalidOperationException("Could not deliver Enter to the owned IP Lookup HWND.");
    }

    [DllImport("user32.dll")] private static extern nint GetFocus();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint target, out uint process);
    [DllImport("user32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool PostMessage(nint target, uint message, nuint wParam, nint lParam);
}
