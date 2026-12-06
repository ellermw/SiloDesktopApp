using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Services;
using SiloPlayer.Helpers;
using SiloPlayer.Player;
using SiloPlayer.Services;
using SiloPlayer.Views;
using SiloPlayer.Views.Dialogs;
using Windows.Graphics;

/// <summary>
/// "Report an issue" from the player (official #5579 at bc17dc056: PlayerControlsParts.tsx MoreMenuItems, VideoPlayer.tsx
/// handleReportProblem, playback/WatchIssueReport.tsx) on the actual player: last in the native More menu, wide and
/// compact, while the viewer can report and gone when not; choosing it goes through the Lua controls to the report
/// dialog over the video, with the episode at its position, the playback line and no version picker. The dialog pauses
/// playing video and resumes it on close, leaves a paused video paused, and leaves a watch party playing; the sent report
/// carries the session, position, file and mpv's observations. Over the player from a 444x484 window to 1904x1064, and at
/// Extra Large, the body fills the dialog down to the commands' 16px gap and every line is either visible or below a fading
/// edge it scrolls to. View issue ends playback and opens the issue, as following the WebUI's link off the watch route does.
/// </summary>
internal static partial class PlaybackChapterMenuNativeFixture
{
    private static async Task ReportAsync(Window owner, PlayerService service, PlaybackManager manager, MpvPlayer mpv, MpvVideoWindow video,
        SiloApiClient api, ChapterWire wire, FieldInfo appServices, IServiceProvider chapterServices,
        Func<bool, Task<object>> open, Func<Task<JsonElement>> query)
    {
        var session = new ReportSession(api, appServices, chapterServices, manager);
        var store = session.Store;
        try
        {
            CallIfPresent(service, "PublishNativeMenuScopes");
            await Until(() => store.CanReport, "The player did not read the reporting status.");
            await UntilAsync(async () => (await query()).GetProperty("report_available").GetBoolean(), "The Lua controls were not told the report is offered.");

            api.InvalidateAccessContext();
            await Until(() => store.CanReport, "The player did not re-read the reporting status after access invalidation without another menu publication.");
            await UntilAsync(async () => (await query()).GetProperty("report_available").GetBoolean(), "The Lua controls did not restore the report after access invalidation.");

            // Make the second invalidation cancel the replacement read, not just drop another completed answer.
            var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Volatile.Write(ref wire.HoldNextIssueStatus, held);
            api.InvalidateAccessContext();
            await held.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await UntilAsync(async () => !(await query()).GetProperty("report_available").GetBoolean(), "The Lua controls still offer the report while status is unknown.");
            api.InvalidateAccessContext();
            await Until(() => store.CanReport, "The player did not recover after a second invalidation cancelled its status read.");
            await UntilAsync(async () => (await query()).GetProperty("report_available").GetBoolean(), "The Lua controls did not restore the report after two invalidations.");

            // The old probe stopped after three tries. Recover on the fourth without reopening More.
            Volatile.Write(ref wire.FailNextIssueStatus, 3);
            api.InvalidateAccessContext();
            await Until(() => store.CanReport, "The player did not recover after three failed status reads.");
            await UntilAsync(async () => (await query()).GetProperty("report_available").GetBoolean(), "The Lua controls did not restore the report after three failed status reads.");

            foreach (var (width, height, compact) in new[] { (1280, 720, false), (460, 700, true) })
            {
                owner.AppWindow.MoveAndResize(new RectInt32(-20000, -20000, width, height)); video.SynchronizePosition();
                await Task.Delay(250);
                var suffix = compact ? "narrow" : "wide";
                Playing(service, mpv, true); await Until(() => !mpv.IsPaused, "The synthetic video did not play.");

                // Playing video fades the controls during the dialogs; let them fade back in and any earlier gesture expire.
                await ControlsShown(mpv);
                var menu = await open(compact);
                var list = (ListView)Get(menu, "_list")!;
                var rows = list.Items.OfType<ListViewItem>().ToArray();
                Require(string.Join(",", rows.Select(row => (string)row.Tag)) == (compact ? "audio,chapters,fill,stats,pip,report" : "fill,stats,pip,report"),
                    $"{suffix} More did not list Report an issue last: " + string.Join(",", rows.Select(row => (string)row.Tag)));
                var report = rows[^1];
                Require(report.IsEnabled && AutomationProperties.GetName(report).StartsWith("Report an issue", StringComparison.Ordinal) &&
                    Descendants<TextBlock>(report).Any(text => text.Text == "Report an issue") &&
                    Descendants<Microsoft.UI.Xaml.Shapes.Path>(report).Any(), "Report an issue lost its label or Flag icon.");
                await Capture(menu, $"more-report-{suffix}.png");
                Call(menu, "Select", "report", true);
                var dialog = await DialogAsync(service, $"Choosing Report an issue in {suffix} More did not open the report over the player.");
                Require(mpv.IsPaused, "Opening the report did not pause playing video.");
                Require(!ReferenceEquals(dialog.XamlRoot, ((FrameworkElement)owner.Content).XamlRoot), "The report did not open in the player's dialog host over the video.");
                var texts = Texts(dialog);
                Require(texts.Any(text => text.StartsWith("1883 · S01E02 · Behind Us, a Cliff · at 0:", StringComparison.Ordinal)) &&
                    texts.Contains("Playback details (version and timestamp) are included. Only you and the admins can see your report.") &&
                    !Descendants<ComboBox>(dialog).Any(box => box.Visibility == Visibility.Visible && box.ActualHeight > 0),
                    "The player's report lacks its subject at the position, the playback line, or shows a version picker: " + string.Join(" | ", texts));
                ReportIssueDialogNativeFixture.RequireBody(dialog, "player " + suffix);
                await Task.Delay(250);
                await Capture(dialog, $"report-dialog-player-{suffix}");
                await CaptureOverPlayerAsync(video.Hwnd, HostHwnd(dialog), $"report-over-player-{suffix}.png");

                if (!compact)
                {
                    dialog.Hide();
                    await ClosedAsync(service);
                    await Until(() => !mpv.IsPaused, "Closing the report did not resume the video it paused.");

                    Playing(service, mpv, false); await Until(() => mpv.IsPaused, "The synthetic video did not pause.");
                    _ = (Task)Call(service, "ShowReportIssueDialogAsync")!;
                    dialog = await DialogAsync(service, "The report did not open over paused video.");
                    Require(mpv.IsPaused, "The report changed paused video.");
                    dialog.Hide();
                    await ClosedAsync(service); await Task.Delay(300);
                    Require(mpv.IsPaused, "Closing the report resumed video the viewer had paused.");

                    Playing(service, mpv, true); await Until(() => !mpv.IsPaused, "The synthetic video did not play.");
                    // As SetWatchTogetherPlayback does on a change, without its join pause (the party is playing).
                    Property(service, "IsWatchTogetherPlayback", true); CallIfPresent(service, "PublishNativeMenuScopes");
                    try
                    {
                        _ = (Task)Call(service, "ShowReportIssueDialogAsync")!;
                        dialog = await DialogAsync(service, "The report did not open in a watch party.");
                        await Task.Delay(300);
                        Require(!mpv.IsPaused, "The report paused a watch party.");
                        dialog.Hide();
                        await ClosedAsync(service); await Task.Delay(300);
                        Require(!mpv.IsPaused, "Closing the report changed a watch party's playback.");
                    }
                    finally { Property(service, "IsWatchTogetherPlayback", false); CallIfPresent(service, "PublishNativeMenuScopes"); }
                    Program.Log("PASS: the player's report pauses playing video and resumes it on close, leaves paused video paused and a watch party playing.");
                    continue;
                }

                await SendAsync(dialog, wire);
                await Capture(dialog, "report-sent-player-narrow");
                // Done closes the thanks: the video the report paused plays again and the player stays.
                Invoke(Command(dialog, "CloseButton"));
                await ClosedAsync(service);
                await Until(() => !mpv.IsPaused, "Done did not resume the video the report paused.");
                Require(session.Requested.Count == 0 && service.State == PlayerState.Expanded, "Done opened a page or left the player.");
                Program.Log("PASS: the player's report sends the session, position, file and mpv observations; Done resumes the video.");
            }

            await HeightsAsync(owner, service, mpv, video, session);

            // Reporting turned off: both More menus drop the entry.
            wire.IssueStatus = "disabled";
            await store.GetFreshAsync();
            Require(!store.CanReport, "The status store did not take the disabled answer.");
            await UntilAsync(async () => !(await query()).GetProperty("report_available").GetBoolean(), "The Lua controls still offer the report after reporting was turned off.");
            Playing(service, mpv, false); await Until(() => mpv.IsPaused, "The synthetic video did not pause.");
            owner.AppWindow.MoveAndResize(new RectInt32(-20000, -20000, 460, 700)); video.SynchronizePosition();
            await Task.Delay(250);
            await ControlsShown(mpv);
            var withdrawn = await open(true);
            Require(string.Join(",", ((ListView)Get(withdrawn, "_list")!).Items.OfType<ListViewItem>().Select(row => (string)row.Tag)) == "audio,chapters,fill,stats,pip",
                "More still lists Report an issue after reporting was turned off.");
            Call(withdrawn, "Input", "cancel");
            await Until(() => Menu(service) == null, "More did not close.");
            Program.Log("PASS: Report an issue is last in wide and compact More while the viewer can report, and gone once reporting is off.");
        }
        finally
        {
            foreach (var popup in Microsoft.UI.Xaml.Media.VisualTreeHelper.GetOpenPopupsForXamlRoot(((FrameworkElement)owner.Content).XamlRoot)) popup.IsOpen = false;
            if (Get(service, "_nativeSubtitleDialog") is ContentDialog shown) shown.Hide();
            wire.IssueStatus = "available";
            session.Dispose();
            CallIfPresent(service, "PublishNativeMenuScopes");
            if (service.State != PlayerState.Expanded) { service.SetState(PlayerState.Expanded); video.SynchronizePosition(); }
            owner.AppWindow.MoveAndResize(new RectInt32(-20000, -20000, 460, 700)); video.SynchronizePosition();
            Playing(service, mpv, false);
            await Until(() => mpv.IsPaused, "The synthetic video did not pause after the report checks.");
            await ControlsShown(mpv);
        }
    }

    /// <summary>
    /// The dialog over the player from the small window up to full HD, and at Extra Large text: the body runs to the commands'
    /// 16px gap, and every line is either visible or below a fading edge it scrolls to; scrolled to the end, the last line shows.
    /// </summary>
    private static async Task HeightsAsync(Window owner, PlayerService service, MpvPlayer mpv, MpvVideoWindow video, ReportSession session)
    {
        try
        {
            foreach (var (width, height, xl) in new[]
            {
                (460, 500, false), (460, 616, false), (460, 700, false), (1280, 720, false), (1920, 1080, false),
                (460, 616, true), (460, 700, true), (1280, 720, true),
            })
            {
                session.TextScale(xl ? "x-large" : "default");
                owner.AppWindow.MoveAndResize(new RectInt32(-20000, -20000, width, height)); video.SynchronizePosition();
                await Task.Delay(300);
                Playing(service, mpv, false); await Until(() => mpv.IsPaused, "The synthetic video did not pause.");
                _ = (Task)Call(service, "ShowReportIssueDialogAsync")!;
                var dialog = await DialogAsync(service, $"The report did not open over a {width}x{height} player.");
                try
                {
                    await Task.Delay(300); dialog.UpdateLayout();
                    var root = dialog.XamlRoot!.Size;
                    var name = $"report-height-{root.Width:0}x{root.Height:0}{(xl ? "-xl" : "")}";
                    if (xl)
                        Require(Descendants<TextBlock>(dialog).First(text => text.Text.StartsWith("1883 · ", StringComparison.Ordinal)).FontSize >= 17.4,
                            "Extra Large did not scale the player's report.");
                    ReportIssueDialogNativeFixture.RequireBody(dialog, name);
                    var scroll = Descendants<ScrollViewer>(dialog).First(viewer => viewer.Content is StackPanel);
                    await CaptureOverPlayerAsync(video.Hwnd, HostHwnd(dialog), name + ".png");
                    var scrollable = scroll.ScrollableHeight;
                    if (scrollable > 0.5)
                    {
                        scroll.ChangeView(null, scroll.ScrollableHeight, null, true);
                        await Until(() => Math.Abs(scroll.VerticalOffset - scroll.ScrollableHeight) < 1, $"{name}: the body did not scroll to its end.");
                        await Task.Delay(200); dialog.UpdateLayout();
                        ReportIssueDialogNativeFixture.RequireBody(dialog, name + " at the end");
                        var line = Descendants<TextBlock>(scroll).Single(text => text.Text == "Playback details (version and timestamp) are included. Only you and the admins can see your report.");
                        var bounds = line.TransformToVisual(scroll).TransformBounds(new Windows.Foundation.Rect(0, 0, line.ActualWidth, line.ActualHeight));
                        Require(bounds.Top >= -1 && bounds.Bottom <= scroll.ActualHeight + 1, $"{name}: scrolled to the end, the playback line is still cut.");
                        await CaptureOverPlayerAsync(video.Hwnd, HostHwnd(dialog), name + "-end.png");
                    }
                    Program.Log($"PASS: {name}: the body runs to the commands' 16px gap; {(scrollable > 0.5 ? $"it scrolls {scrollable:0}px with its lane and fade, and its end shows" : "everything fits")}.");
                }
                finally { dialog.Hide(); await ClosedAsync(service); }
            }
        }
        finally { session.TextScale("default"); }
    }

    /// <summary>
    /// View issue, last because it ends playback: the report closes, the player closes as its Exit control does (leaving the
    /// watch route in the WebUI unmounts the player), and the issue opens.
    /// </summary>
    private static async Task ReportViewIssueAsync(Window owner, PlayerService service, PlaybackManager manager, MpvPlayer mpv, MpvVideoWindow video,
        SiloApiClient api, ChapterWire wire, FieldInfo appServices, IServiceProvider chapterServices)
    {
        service.SetState(PlayerState.Expanded);
        SetWindowRgn(video.Hwnd, IntPtr.Zero, true);
        owner.AppWindow.MoveAndResize(new RectInt32(-20000, -20000, 1280, 720)); video.SynchronizePosition();
        await Task.Delay(300);
        var session = new ReportSession(api, appServices, chapterServices, manager);
        try
        {
            CallIfPresent(service, "PublishNativeMenuScopes");
            await Until(() => session.Store.CanReport, "The player did not read the reporting status.");
            Playing(service, mpv, true); await Until(() => !mpv.IsPaused, "The synthetic video did not play.");
            _ = (Task)Call(service, "ShowReportIssueDialogAsync")!;
            var dialog = await DialogAsync(service, "The report did not open for View issue.");
            await SendAsync(dialog, wire);
            Invoke(Command(dialog, "PrimaryButton"));
            await Until(() => service.State == PlayerState.Idle && session.Requested.Count == 1, "View issue did not close the player and open the issue.");
            Require(session.Requested[0].Page == typeof(IssueDetailPage) && Equals(session.Requested[0].Parameter, "rep-new"), "View issue opened " + session.Requested[0]);
            Require(Get(service, "_playbackManager") == null && Get(service, "_nativeSubtitleDialog") == null, "View issue left the playback session or the dialog.");
            Program.Log("PASS: View issue ends playback, as the WebUI's link off the watch route does, and opens the issue.");
        }
        finally { session.Dispose(); }
    }

    /// <summary>Chooses Video and sends; the sent body carries the playback and mpv's observations.</summary>
    private static async Task SendAsync(ReportIssueDialog dialog, ChapterWire wire)
    {
        wire.IssueCreated.Clear();
        Invoke(Descendants<PillButton>(dialog).Single(pill => ((TextBlock)pill.Content).Text == "Video"));
        await Until(() => dialog.Model.CanSubmit, "The report did not accept a category.");
        Invoke(Command(dialog, "PrimaryButton"));
        await Until(() => dialog.Model.Created != null && Text(Command(dialog, "PrimaryButton")) == "View issue", "The report was not sent.");
        await Task.Delay(200);
        var body = wire.IssueCreated.Single();
        var observations = body.GetProperty("client_observations");
        Require(body.GetProperty("target").GetProperty("kind").GetString() == "episode" &&
            body.GetProperty("target").GetProperty("content_id").GetString() == "synthetic-chapters" &&
            body.GetProperty("category").GetString() == "video" &&
            body.GetProperty("playback_session_id").GetString() == "native-chapter-fixture" &&
            body.GetProperty("position_ms").GetInt64() >= 0 && body.GetProperty("media_file_id").GetString() == "42" &&
            observations.GetProperty("decode_engine").GetString() is { } engine && (engine == "mpv" || engine.StartsWith("mpv:", StringComparison.Ordinal)) &&
            (!observations.TryGetProperty("dropped_frames", out var dropped) || dropped.GetInt64() >= 0) && !observations.TryGetProperty("subtitle_delay_ms", out _),
            "The player's report body: " + body);
        Program.Log("Player report sent: " + body);
    }

    /// <summary>The app's reporting services and an episode for the report; disposing puts the fixture's own back.</summary>
    private sealed class ReportSession : IDisposable
    {
        internal readonly IssueStatusStore Store;
        internal readonly List<(Type Page, object? Parameter)> Requested = [];
        private readonly SettingsService _settings;
        private readonly FieldInfo _app;
        private readonly IServiceProvider _previous;
        private readonly SiloPlayer.Core.Models.Playback.WatchDetailResponse _detail;
        private readonly (string Type, string Title) _original;

        internal ReportSession(SiloApiClient api, FieldInfo app, IServiceProvider previous, PlaybackManager manager)
        {
            (_app, _previous) = (app, previous);
            var issues = new IssuesApi(api);
            Store = new IssueStatusStore(issues, api);
            // Navigate needs a frame before it asks the request handler.
            var navigation = new NavigationService { Frame = new Frame() };
            navigation.NavigationRequestHandler = (type, parameter) => { Requested.Add((type, parameter)); return true; };
            _settings = new SettingsService(Path.Combine(Program.ResultDirectory, "report-player-settings"));
            TextScale("default");
            var accessibility = new AccessibilityService(_settings, new ThemeService(_settings, new SettingsApi(api)));
            _detail = manager.WatchDetail!;
            _original = (_detail.Type, _detail.Title);
            _detail.Type = "episode"; _detail.Title = "Behind Us, a Cliff"; _detail.SeriesTitle = "1883"; _detail.SeasonNumber = 1; _detail.EpisodeNumber = 2;
            app.SetValue(null, new ReportServices(previous, new()
            {
                [typeof(IssuesApi)] = issues, [typeof(IssueStatusStore)] = Store, [typeof(NavigationService)] = navigation,
                [typeof(AccessibilityService)] = accessibility,
            }));
        }

        internal void TextScale(string scale)
        {
            var prefs = _settings.Load(); prefs.UiTextScale = scale; _settings.Save(prefs);
        }

        public void Dispose()
        {
            _detail.Type = _original.Type; _detail.Title = _original.Title;
            _detail.SeriesTitle = null; _detail.SeasonNumber = null; _detail.EpisodeNumber = null;
            _app.SetValue(null, _previous);
            Store.Dispose();
        }
    }

    private static void Playing(PlayerService service, MpvPlayer mpv, bool playing) => service.SetPaused(!playing);
    private static async Task ControlsShown(MpvPlayer mpv) { mpv.SendScriptMessage("osc-show"); await Task.Delay(600); }

    private static async Task<ReportIssueDialog> DialogAsync(PlayerService service, string message)
    {
        await Until(() => Get(service, "_nativeSubtitleDialog") is ReportIssueDialog { IsLoaded: true } d &&
            d.Model.StatusState == SiloPlayer.ViewModels.ReportIssueStatusState.Ready, message);
        var dialog = (ReportIssueDialog)Get(service, "_nativeSubtitleDialog")!;
        await Task.Delay(200); dialog.UpdateLayout();
        return dialog;
    }

    private static async Task ClosedAsync(PlayerService service)
        => await Until(() => Get(service, "_nativeSubtitleDialog") == null && ((SemaphoreSlim)Get(service, "_playbackDialogGate")!).CurrentCount == 1,
            "The report dialog did not release the player.");

    private static async Task UntilAsync(Func<Task<bool>> ready, string message)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (!await ready()) { if (watch.Elapsed > TimeSpan.FromSeconds(8)) throw new InvalidOperationException(message); await Task.Delay(40); }
    }

    private static List<string> Texts(ContentDialog dialog) => Descendants<TextBlock>(dialog)
        .Where(text => text.ActualHeight > 0 && text.Visibility == Visibility.Visible).Select(text => text.Text).ToList();
    private static Button Command(ContentDialog dialog, string name) => Descendants<Button>(dialog).Single(button => button.Name == name);
    private static string Text(Button button) => button.Content switch
    {
        string text => text,
        TextBlock block => block.Text,
        _ => string.Join("", Descendants<TextBlock>(button).Select(block => block.Text)),
    };
    private static void Invoke(Button button) => ((IInvokeProvider)new ButtonAutomationPeer(button).GetPattern(PatternInterface.Invoke)).Invoke();
    private static async Task Capture(ContentDialog dialog, string name)
    {
        dialog.UpdateLayout(); await Task.Delay(150);
        try { await MediaParityNativeFixture.CaptureAsync(dialog, name + ".png"); }
        catch (Exception error) { Program.Log($"Capture {name} unavailable: {error.Message}"); }
    }

    private static IntPtr HostHwnd(ContentDialog dialog)
        => Microsoft.UI.Win32Interop.GetWindowFromWindowId(dialog.XamlRoot!.ContentIslandEnvironment.AppWindowId);

    [ComImport, Guid("3628E81B-3CAC-4C60-B7F4-23CE0E0C3356"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ICaptureWindow
    {
        IntPtr CreateForWindow(IntPtr hwnd, in Guid iid);
    }

    /// <summary>The fixture's own video and dialog host windows, composed as the screen shows them (never a display or another application).</summary>
    private static async Task CaptureOverPlayerAsync(IntPtr videoHwnd, IntPtr hostHwnd, string name)
    {
        try
        {
            var device = Microsoft.Graphics.Canvas.CanvasDevice.GetSharedDevice();
            using var videoBitmap = await WindowBitmapAsync(videoHwnd, device);
            using var hostBitmap = await WindowBitmapAsync(hostHwnd, device);
            var bounds = GetWindowRect(videoHwnd, out var videoBounds);
            bounds &= GetWindowRect(hostHwnd, out var hostBounds);
            Require(bounds, "Cannot read the player windows.");
            var size = hostBitmap.SizeInPixels;
            using var target = new Microsoft.Graphics.Canvas.CanvasRenderTarget(device, size.Width, size.Height, 96);
            using (var session = target.CreateDrawingSession())
            {
                session.Clear(Microsoft.UI.Colors.Black);
                session.DrawImage(videoBitmap, videoBounds.Left - hostBounds.Left, videoBounds.Top - hostBounds.Top);
                session.DrawImage(hostBitmap, 0, 0);
            }
            await target.SaveAsync(Path.Combine(Program.ResultDirectory, name), Microsoft.Graphics.Canvas.CanvasBitmapFileFormat.Png);
        }
        catch (Exception error) { Program.Log($"Capture {name} unavailable: {error.Message}"); }
    }

    private static async Task<Microsoft.Graphics.Canvas.CanvasBitmap> WindowBitmapAsync(IntPtr hwnd, Microsoft.Graphics.Canvas.CanvasDevice device)
    {
        var factory = Windows.Graphics.Capture.GraphicsCaptureItem.As<ICaptureWindow>();
        var pointer = factory.CreateForWindow(hwnd, new Guid("79C3F95B-31F7-4EC2-A464-632EF5D30760"));
        Windows.Graphics.Capture.GraphicsCaptureItem item;
        try { item = Windows.Graphics.Capture.GraphicsCaptureItem.FromAbi(pointer); }
        finally { Marshal.Release(pointer); }
        using var frames = Windows.Graphics.Capture.Direct3D11CaptureFramePool.CreateFreeThreaded(device,
            Windows.Graphics.DirectX.DirectXPixelFormat.B8G8R8A8UIntNormalized, 2, item.Size);
        using var session = frames.CreateCaptureSession(item);
        var arrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        frames.FrameArrived += (_, _) => arrived.TrySetResult();
        session.StartCapture();
        await arrived.Task.WaitAsync(TimeSpan.FromSeconds(5));
        using var frame = frames.TryGetNextFrame();
        return Microsoft.Graphics.Canvas.CanvasBitmap.CreateFromDirect3D11Surface(device, frame.Surface);
    }

    private sealed class ReportServices(IServiceProvider fallback, Dictionary<Type, object> owned) : IServiceProvider
    {
        public object? GetService(Type type) => owned.TryGetValue(type, out var service) ? service : fallback.GetService(type);
    }
}
