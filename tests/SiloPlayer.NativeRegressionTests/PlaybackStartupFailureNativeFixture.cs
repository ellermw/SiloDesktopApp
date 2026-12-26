using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using SiloPlayer;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Services;
using SiloPlayer.Helpers;
using SiloPlayer.Player;
using SiloPlayer.Services;
using SiloPlayer.ViewModels;

internal static class PlaybackStartupFailureNativeFixture
{
    private const BindingFlags Flags = BindingFlags.Instance | BindingFlags.NonPublic;
    internal static async Task RunAsync(string? requestedMode = null)
    {
        var mode = requestedMode ?? Environment.GetEnvironmentVariable("SILO_NATIVE_STARTUP_FAILURE_MODE") ?? "initial";
        using var media = new IgnoredRangeServer { ValidMedia = mode != "initial", HoldOpen = mode is "abandoned" or "timeout" };
        using var wire = new Wire(media.Origin);
        using var http = new HttpClient(wire);
        var api = new SiloApiClient(http); api.SetBaseUrl("https://startup-failure.fixture.invalid");
        using var auth = new AuthService(api, new AuthApi(api));
        auth.SetTokens("fixture-access", "fixture-refresh", 86400);
        auth.SetCurrentUser(new() { Id = "fixture", Username = "Fixture", Role = "user" });
        auth.SelectProfile("fixture", profile: new() { Id = "fixture", Name = "Fixture", IsPrimary = true });
        var settings = new SettingsService(Path.Combine(Program.ResultDirectory, "local"));
        var local = settings.Load(); local.SiloCastEnabled = false; settings.Save(local);
        var slot = typeof(App).GetField("_services", BindingFlags.Static | BindingFlags.NonPublic)!;
        var main = typeof(App).GetProperty(nameof(App.MainWindowInstance))!;
        var original = slot.GetValue(null); var originalMain = main.GetValue(null);
        await using var provider = new ServiceCollection().AddSingleton(api).AddSingleton(auth).AddSingleton(settings).AddSingleton(http)
            .AddSingleton<CredentialStore>().AddSingleton<AuthApi>().AddSingleton<SettingsApi>().AddSingleton<CatalogApi>()
            .AddSingleton<RequestsApi>().AddSingleton<NotificationsApi>().AddSingleton<PlaybackApi>().AddSingleton<HistoryImportApi>()
            .AddSingleton<WatchProvidersApi>().AddSingleton<RecommendationsApi>().AddSingleton<CollectionsApi>()
            .AddSingleton<EventChannelClient>().AddSingleton<ThemeService>().AddSingleton<AccessibilityService>()
            .AddSingleton<NavigationService>().AddSingleton<MainViewModel>().AddSingleton<SettingsViewModel>()
            .AddSingleton<CardOverlayService>().AddSingleton<UICustomizationService>().AddSingleton<ToastService>()
            .AddSingleton<EpisodeSpoilerPreferences>().AddSingleton<PlayerService>()
            .AddSingleton<SiloPlayer.Services.SiloCast.SiloCastReceiverService>()
            .AddSingleton(new ImageService(Path.Combine(Program.ResultDirectory, "images")))
            .AddSingleton<ItemDetailPrefetchCache>().BuildServiceProvider();
        slot.SetValue(null, provider);
        var service = provider.GetRequiredService<PlayerService>();
        using var manager = new PlaybackManager(provider.GetRequiredService<PlaybackApi>(), provider.GetRequiredService<CatalogApi>(), auth, api);
        MainWindow? window = null;
        try
        {
            window = new MainWindow(); main.SetValue(null, window);
            var root = (FrameworkElement)window.Content;
            var nav = (NavigationView)root.FindName("NavView");
            nav.Loaded -= (RoutedEventHandler)typeof(MainWindow).GetMethod("NavView_Loaded", Flags)!.CreateDelegate(typeof(RoutedEventHandler), window);
            window.AppWindow.Move(new(-20000, -20000)); window.AppWindow.ResizeClient(new(1280, 720)); window.AppWindow.Show(false);
            await Task.Delay(120);
            if (mode == "outage")
            {
                await VerifyStartOutageAsync(service, wire, window, root, api);
                return;
            }
            manager.UseWatchDetail(new() { ContentId = "fixture-episode", Type = "episode", Versions = [new() { FileId = 42, Duration = 1200, Bitrate = 1536, Container = "mkv", CodecAudio = "aac", AudioTracks = [new() { Language = "eng", Default = true }] }] });
            await manager.StartSessionAsync(42, 649.47);
            manager.UpdatePosition(649.47, true);
            Call(service, "EnsureMpvInitialized");
            var mpv = (MpvPlayer)Field(service, "_mpv")!;
            mpv.SetProperty("ao", "null");
            Set(service, "_playbackManager", manager);
            Property(service, "ContentId", "fixture-episode"); Property(service, "Versions", manager.WatchDetail!.Versions);
            service.SetState(PlayerState.Expanded);
            var preparedType = typeof(PlayerService).GetNestedType("PreparedPlaybackTransport", BindingFlags.NonPublic)!;
            var url = media.Origin + "/stream/direct/fixture";
            var prepared = Activator.CreateInstance(preparedType, Flags | BindingFlags.Public, null,
                [PlaybackTransportPlanner.Plan("direct", url), url, mode == "initial" ? 649.47d : 0d, 0d, 0d, (double?)1200d, true], null)!;
            if (mode == "stale")
            {
                // Queue the old attempt's terminal UI action, then synchronously
                // accept a newer native load before the dispatcher can run it.
                Call(service, "EnterPlaybackTerminalState", new InvalidOperationException("Fixture old attempt"), 0d, "fixture-old", false);
            }
            Call(service, "ApplyPreparedTransport", prepared); Call(service, "BeginMpvLoad", prepared, false);
            if (mode == "timeout")
            {
                await Until(() => media.Requests > 0, 8, "Native media did not open before the startup deadline.");
                Call(service, "CancelPendingFileLoadTimeout");
                var watchdog = new CancellationTokenSource();
                Set(service, "_fileLoadTimeoutCts", watchdog);
                Set(service, "_consecutiveFileLoadTimeouts", 1);
                await (Task)Call(service, "MonitorFileLoadAsync", (long)Field(service, "_fileLoadGeneration")!,
                    watchdog, manager, manager.SessionId, service.ContentId, TimeSpan.Zero)!;
                await Until(() => wire.Failures.Count > 0, 3, "The file-load watchdog did not report the startup timeout.");
                var timeout = wire.Failures.ToArray();
                Check(timeout.Length == 1 && timeout[0].GetProperty("failure_classification").GetString() == "startup_timeout",
                    "The file-load watchdog must report one classified startup timeout.");
                media.ReleaseHold();
                var timeoutError = (FrameworkElement)root.FindName("ErrorState");
                // The watchdog owns the queued close and error presentation.
                // Let that callback finish before disposing the shell it uses.
                await Until(() => service.State == PlayerState.Idle && timeoutError.Visibility == Visibility.Visible,
                    8, "The startup watchdog did not finish closing and presenting its error.");
                Check(wire.Stops > 0, "The startup watchdog did not release its playback session.");
                Program.Log("PASS: a real pending native load reported one startup_timeout, closed, and presented its error.");
                return;
            }
            if (mode == "abandoned")
            {
                await Until(() => media.Requests > 0, 8, "Native media did not open before the viewer left.");
                Check(!(bool)Field(service, "_transportHasFirstOutput")!, "Abandoned fixture unexpectedly reached first output.");
                var close = service.CloseAsync();
                media.ReleaseHold();
                await close;
                await Until(() => wire.Stops > 0, 4, "Abandoned playback did not release its session.");
                Check(wire.Failures.IsEmpty, "Viewer departure before first output emitted plan_failed.");
                Program.Log("PASS: viewer departure during a real native load released the session without plan_failed.");
                return;
            }
            if (mode != "initial")
            {
                await Until(() => (bool)Field(service, "_transportHasFirstOutput")!, 8, "Valid native media never produced output.");
                if (mode == "post-output")
                {
                    Call(service, "EnterPlaybackTerminalState", new InvalidOperationException("Fixture interrupted output"), 1d, "fixture-late", false);
                    await Task.Delay(150);
                    Check(Field(service, "_playbackTerminalState") != null, "Post-output failure lost its Retry/Exit state.");
                }
                var native = (MpvVideoWindow)Field(service, "_videoWindow")!;
                Check(service.State == PlayerState.Expanded && IsWindowVisible(native.Hwnd) && ((FrameworkElement)root.FindName("ErrorState")).Visibility != Visibility.Visible && wire.Stops == 0,
                    "Startup failure cleanup hid or retired usable/newer native playback.");
                Program.Log($"PASS: actual native first output retained for {mode}; no stale XAML error or session retirement.");
                return;
            }
            await Until(() => media.Requests > 0 &&
                (service.ErrorMessage != null || ((FrameworkElement)root.FindName("ErrorState")).Visibility == Visibility.Visible),
                12, "Real HTTP200 range rejection did not reach the playback failure path.");
            await Task.Delay(500);
            var video = (MpvVideoWindow)Field(service, "_videoWindow")!;
            var error = (FrameworkElement)root.FindName("ErrorState");
            Program.Log($"TRACE: HTTP200 ignored ranges={media.Requests}; firstOutput={Field(service, "_transportHasFirstOutput")}; state={service.State}; nativeVisible={IsWindowVisible(video.Hwnd)}; errorVisible={error.Visibility == Visibility.Visible}; stops={wire.Stops}; reopens={wire.Starts}.");
            Check(service.State == PlayerState.Idle && !IsWindowVisible(video.Hwnd) && error.Visibility == Visibility.Visible,
                "Startup failure stranded the shell behind a visible native video window without a usable XAML error.");
            await Until(() => wire.Stops > 0, 4, "Failed startup did not release its playback session.");
            var failures = wire.Failures.ToArray();
            Check(failures.Length == 1, $"Expected one plan_failed for the failed plan and retry, received {failures.Length}.");
            var failure = failures[0];
            Check(failure.GetProperty("plan_id").GetString() == "fixture-plan" &&
                failure.GetProperty("plan_attempt_key").GetString() == "fixture-key" &&
                failure.GetProperty("failure_classification").GetString() == "direct_transport_error" &&
                !failure.GetProperty("diagnostics").EnumerateObject().Any(),
                "Plan failure must identify the failed native direct route using only a fixed classification.");
            Check(wire.Progress.Count > 0 && wire.Progress.All(p => p >= 647), "Failed resumed startup overwrote watch progress with zero.");
            var dismiss = FindButton(error);
            ((IInvokeProvider)new ButtonAutomationPeer(dismiss).GetPattern(PatternInterface.Invoke)).Invoke();
            await Until(() => ((FrameworkElement)root.FindName("LoadingOverlay")).Visibility == Visibility.Collapsed, 2, "Go Back failed to dismiss the startup error.");
            var frame = (Frame)root.FindName("ContentFrame");
            Check(frame.Navigate(typeof(SiloPlayer.Views.SettingsPage)), "Shell navigation rejected Settings after failed startup."); await Task.Delay(150);
            Check(frame.Content is SiloPlayer.Views.SettingsPage, "Shell navigation remained unusable after failed startup.");
            Program.Log("PASS: real native initial range failure reports one classified plan_failed, exits the video popup, presents/dismisses a usable error, releases the session, preserves resume progress and leaves shell navigation working.");
        }
        finally
        {
            if (service.State != PlayerState.Idle) await service.CloseAsync();
            Call(service, "ResetFailedMpvInitialization");
            window?.Close(); await Task.Delay(100); main.SetValue(null, originalMain); slot.SetValue(null, original);
        }
    }
    /// <summary>
    /// The viewer presses Play while the server is away for a moment, then while it stays broken (official #5982, #6711):
    /// the loading cover holds still until the start succeeds, and the sixth 500 shows the ordinary error.
    /// </summary>
    private static async Task VerifyStartOutageAsync(PlayerService service, Wire wire, MainWindow window, FrameworkElement root, SiloApiClient api)
    {
        var overlay = (FrameworkElement)root.FindName("LoadingOverlay");
        var cover = (FrameworkElement)root.FindName("LoadingState");
        var error = (FrameworkElement)root.FindName("ErrorState");
        Windows.Foundation.Rect Bounds(FrameworkElement element) => element.TransformToVisual(root)
            .TransformBounds(new(0, 0, element.ActualWidth, element.ActualHeight));
        Call(service, "EnsureMpvInitialized");
        ((MpvPlayer)Field(service, "_mpv")!).SetProperty("ao", "null");

        window.AppWindow.ResizeClient(new(1440, 810)); await Task.Delay(120);
        // Both the shared prefetch and the first foreground /watch read fail.
        wire.WatchFailures.Enqueue(HttpStatusCode.ServiceUnavailable);
        wire.WatchFailures.Enqueue(HttpStatusCode.ServiceUnavailable);
        wire.CapabilityFailures.Enqueue(HttpStatusCode.ServiceUnavailable);
        wire.StartFailures.Enqueue(HttpStatusCode.ServiceUnavailable);
        wire.StartFailures.Enqueue(HttpStatusCode.BadGateway);
        var outage = Stopwatch.StartNew();
        var play = service.PlayAsync("fixture-outage", expectedIdentityContext: api.CaptureIdentityContext());
        await Until(() => wire.CapabilityFailures.IsEmpty, 5, "Play did not retry the required watch read.");
        Check(wire.WatchFailures.IsEmpty && api.TryInvalidateAccessContext(api.CaptureContext(), out _, transportCatchUp: true),
            "The scoped start did not reach reconnect catch-up during preparation.");
        await Until(() => wire.Starts > 0 && overlay.Visibility == Visibility.Visible && cover.ActualWidth > 0, 8,
            "The start did not reach the server behind the loading cover.");
        var before = (Bounds(overlay), Bounds(cover));
        var captured = false;
        while (!play.IsCompleted && wire.Starts < 3)
        {
            Check(overlay.Visibility == Visibility.Visible && cover.Visibility == Visibility.Visible &&
                error.Visibility != Visibility.Visible && service.ErrorMessage == null,
                "A start that is still being asked for showed an error or lost its loading cover.");
            Check((Bounds(overlay), Bounds(cover)) == before, "The loading cover moved while the start was asked for again.");
            if (!captured && wire.Starts == 2)
            {
                captured = true;
                await MediaParityNativeFixture.CaptureAsync(root, "playback-start-outage-loading-1440.png");
            }
            await Task.Delay(30);
        }
        await play;
        // Foreground watch, capabilities and the two rejected STARTs share 0.5 + 1 + 2 + 4 seconds.
        Check(outage.Elapsed.TotalSeconds >= 7, "A preparation retry or reconnect reset the start backoff.");
        Check(captured && wire.Starts == 3 && wire.StartBodies.Distinct().Count() == 1,
            $"The start was not repeated unchanged through the outage: {wire.Starts} requests, {wire.StartBodies.Distinct().Count()} bodies.");
        Check(service.ErrorMessage == null && error.Visibility != Visibility.Visible && service.State == PlayerState.Expanded,
            "The start succeeded after the outage, but the player reported a failure.");
        await Until(() => (bool)Field(service, "_transportHasFirstOutput")! && overlay.Visibility == Visibility.Collapsed, 10,
            "The accepted start never produced native output.");
        await service.CloseAsync();
        Program.Log("PASS: a scoped start through watch, capabilities and START outages survived reconnect and played.");

        window.AppWindow.ResizeClient(new(760, 720)); await Task.Delay(120);
        wire.Starts = 0; wire.StartBodies.Clear();
        for (var i = 0; i < 6; i++) wire.StartFailures.Enqueue(HttpStatusCode.InternalServerError);
        var watch = Stopwatch.StartNew();
        await service.PlayAsync("fixture-outage");
        var seconds = watch.Elapsed.TotalSeconds;
        await Until(() => error.Visibility == Visibility.Visible, 3, "The sixth server error did not show the playback error.");
        Check(wire.Starts == 6 && seconds is > 12 and < 20 && service.State == PlayerState.Idle,
            $"A lasting server error must end after six quick tries: {wire.Starts} tries in {seconds:F1} s.");
        await MediaParityNativeFixture.CaptureAsync(root, "playback-start-outage-error-760.png");
        Program.Log($"PASS: the sixth 500 ended the start after {seconds:F1} s with the ordinary playback error.");
    }
    private static Button FindButton(DependencyObject node)
    {
        if (node is Button b) return b;
        for (var i = 0; i < Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChildrenCount(node); i++)
        {
            try { return FindButton(Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChild(node, i)); } catch (InvalidOperationException) { }
        }
        throw new InvalidOperationException("No dismiss button.");
    }
    private static object? Call(object target, string name, params object?[] args) => target.GetType().GetMethod(name, Flags)!.Invoke(target, args);
    private static object? Field(object target, string name) => target.GetType().GetField(name, Flags)!.GetValue(target);
    private static void Set(object target, string name, object? value) => target.GetType().GetField(name, Flags)!.SetValue(target, value);
    private static void Property(object target, string name, object value) => target.GetType().GetProperty(name)!.SetValue(target, value);
    private static void Check(bool value, string message) { if (!value) throw new InvalidOperationException(message); }
    private static async Task Until(Func<bool> predicate, int seconds, string message) { var watch = Stopwatch.StartNew(); while (!predicate() && watch.Elapsed.TotalSeconds < seconds) await Task.Delay(50); Check(predicate(), message); }
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(nint hwnd);
    private sealed class IgnoredRangeServer : IDisposable
    {
        private readonly HttpListener _listener = new();
        internal string Origin { get; }
        internal int Requests;
        internal bool ValidMedia;
        internal bool HoldOpen;
        private readonly TaskCompletionSource _releaseHold = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal void ReleaseHold() => _releaseHold.TrySetResult();
        private readonly byte[] _wave = Wave();
        internal IgnoredRangeServer()
        {
            var port = new TcpListener(IPAddress.Loopback, 0); port.Start(); var number = ((IPEndPoint)port.LocalEndpoint).Port; port.Stop();
            Origin = "http://127.0.0.1:" + number; _listener.Prefixes.Add(Origin + "/"); _listener.Start(); _ = Serve();
        }
        private async Task Serve()
        {
            try
            {
                while (_listener.IsListening)
                {
                    var context = await _listener.GetContextAsync(); Interlocked.Increment(ref Requests);
                    if (HoldOpen)
                    {
                        await _releaseHold.Task;
                        context.Response.Abort();
                        continue;
                    }
                    if (ValidMedia)
                    {
                        var start = long.Parse((context.Request.Headers["Range"] ?? "bytes=0-").Split('=')[1].Split('-')[0]);
                        if (start >= _wave.Length) { context.Response.StatusCode = 416; context.Response.Close(); continue; }
                        context.Response.StatusCode = 206; context.Response.ContentLength64 = _wave.Length - start;
                        context.Response.Headers["Content-Range"] = $"bytes {start}-{_wave.Length - 1}/{_wave.Length}";
                        await context.Response.OutputStream.WriteAsync(_wave.AsMemory((int)start)); context.Response.Close(); continue;
                    }
                    context.Response.StatusCode = 200; context.Response.ContentLength64 = 1267398497;
                    // The reader must reject these headers, never consume the full body.
                    await context.Response.OutputStream.WriteAsync(new byte[1]); context.Response.Abort();
                }
            }
            catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException or IOException) { }
        }
        private static byte[] Wave()
        {
            const int rate = 48000, size = rate * 4 * 20;
            using var stream = new MemoryStream(); using var writer = new BinaryWriter(stream);
            writer.Write(Encoding.ASCII.GetBytes("RIFF")); writer.Write(size + 36); writer.Write(Encoding.ASCII.GetBytes("WAVEfmt "));
            writer.Write(16); writer.Write((short)1); writer.Write((short)2); writer.Write(rate); writer.Write(rate * 4); writer.Write((short)4); writer.Write((short)16);
            writer.Write(Encoding.ASCII.GetBytes("data")); writer.Write(size); writer.Write(new byte[size]); return stream.ToArray();
        }
        public void Dispose() { ReleaseHold(); _listener.Close(); }
    }
    private sealed class Wire(string origin) : HttpMessageHandler
    {
        internal int Stops, Starts;
        internal List<double> Progress = [];
        internal ConcurrentQueue<JsonElement> Failures = new();
        internal ConcurrentQueue<HttpStatusCode> WatchFailures = new(), CapabilityFailures = new(), StartFailures = new();
        internal ConcurrentQueue<string> StartBodies = new();
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Check(request.RequestUri!.Host == "startup-failure.fixture.invalid", "Unexpected fixture origin.");
            var path = request.RequestUri.AbsolutePath;
            if (path.EndsWith("/playback/capabilities") && CapabilityFailures.TryDequeue(out var unavailable)) return Failed(unavailable);
            if (path.EndsWith("/watch/fixture-outage") && WatchFailures.TryDequeue(out var watchFailure)) return Failed(watchFailure);
            if (path.EndsWith("/watch/fixture-outage"))
                return Json(new { content_id = "fixture-outage", type = "movie", title = "Outage", versions = new[] { new { file_id = 42, duration = 1200, bitrate = 1536, container = "mkv", codec_audio = "aac" } } });
            if (path.EndsWith("/capabilities") && path.Contains("/playback/")) return Json(new { allowed = true, state = "available", installation_id = "fixture-install", protocol_versions = new[] { 3 }, features = new[] { "fixed_media_file_v1", "playback_plan_summary_v1" } });
            if (path.EndsWith("/route-events"))
            {
                using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
                if (body.RootElement.GetProperty("event").GetString() == "plan_failed")
                    Failures.Enqueue(body.RootElement.Clone());
                return new(HttpStatusCode.Accepted);
            }
            if (path.EndsWith("/progress"))
            {
                using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
                Progress.Add(json.RootElement.GetProperty("position").GetDouble()); return Json(new { outcome = "applied" });
            }
            if (request.Method == HttpMethod.Delete) { Interlocked.Increment(ref Stops); return Json(new { outcome = "stopped" }); }
            if (path.EndsWith("/start"))
            {
                StartBodies.Enqueue(await request.Content!.ReadAsStringAsync(ct));
                ++Starts;
                if (StartFailures.TryDequeue(out var failure)) return Failed(failure);
                return Json(new { protocol_version = 3, outcome = "playable", session_id = "fixture-session", playback_plan = new { plan_id = "fixture-plan", plan_attempt_key = "fixture-key", session_id = "fixture-session", effective_media_file_id = 42, delivery = "original_http", active_quality = "original", stream = new { url = origin + "/stream/direct/fixture", protocol = "http_progressive" }, timeline = new { can_seek_anywhere = true }, source = new { bitrate_kbps = 1536, duration_seconds = 1200 }, selected_tracks = new { audio = new { id = "file:42:audio:0", index = 0 } }, subtitle = new { mode = "off", inventory = Array.Empty<object>() } } });
            }
            return Json(new { items = Array.Empty<object>(), settings = Array.Empty<object>(), profiles = Array.Empty<object>(), sections = Array.Empty<object>() });
        }
        private static HttpResponseMessage Failed(HttpStatusCode status) => new(status) { Content = new StringContent("") };
        private static HttpResponseMessage Json(object value) => new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json") };
    }
}
