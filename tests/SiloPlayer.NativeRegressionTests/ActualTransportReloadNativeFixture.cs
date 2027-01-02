using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using SiloPlayer.ViewModels;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Models.Playback;
using SiloPlayer.Core.Services;
using SiloPlayer.Player;
using SiloPlayer.Services;
using Windows.Graphics;

internal static partial class ActualTransportReloadNativeFixture
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

    internal static async Task VerifyAbandonedHlsRequestAsync()
    {
        await VerifyHlsRetryAsync(HlsDownstream.GracefulClose);
        await VerifyHlsRetryAsync(HlsDownstream.Reset);
        await VerifyHlsRetryAsync(HlsDownstream.Open);
        await VerifyHlsRetryAsync(HlsDownstream.HalfClose);
    }

    private enum HlsDownstream { GracefulClose, Reset, Open, HalfClose }

    private static async Task VerifyHlsRetryAsync(HlsDownstream state)
    {
        using var web = new TcpListener(IPAddress.Loopback, 0);
        web.Start();
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var requests = 0;
        var firstResponse = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var origin = (IPEndPoint)web.LocalEndpoint;
        var serving = Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                using var upstream = await web.AcceptTcpClientAsync(stop.Token);
                var stream = upstream.GetStream();
                using var headers = new StreamReader(stream, leaveOpen: true);
                while (await headers.ReadLineAsync(stop.Token) is { Length: > 0 }) { }
                var attempt = Interlocked.Increment(ref requests);
                var response = attempt == 1
                    ? "HTTP/1.1 404 Not Found\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"u8.ToArray()
                    : "HTTP/1.1 200 OK\r\nContent-Length: 8\r\nConnection: close\r\n\r\n#EXTM3U\n"u8.ToArray();
                await stream.WriteAsync(response, stop.Token);
                firstResponse.TrySetResult();
            }
        });
        using var proxy = new HlsProxy($"http://{origin}/master.m3u8");
        var relayed = new Uri(proxy.Start());
        try
        {
            using var downstream = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            await downstream.ConnectAsync(IPAddress.Loopback, relayed.Port, stop.Token);
            using var stream = new NetworkStream(downstream);
            await stream.WriteAsync(Encoding.ASCII.GetBytes(
                $"GET {relayed.PathAndQuery} HTTP/1.1\r\nHost: {relayed.Authority}\r\nConnection: close\r\n\r\n"), stop.Token);
            await firstResponse.Task.WaitAsync(stop.Token);
            if (state is HlsDownstream.GracefulClose or HlsDownstream.Reset)
            {
                if (state == HlsDownstream.Reset)
                    downstream.Close(0);
                else
                    downstream.Close();
                await Task.Delay(TimeSpan.FromMilliseconds(3600), stop.Token);
                Require(Volatile.Read(ref requests) == 1, $"The proxy retried upstream after downstream {state}.");
                Program.Log($"PASS: abandoned HLS request issued one upstream GET and no retry after downstream {state}.");
            }
            else
            {
                if (state == HlsDownstream.HalfClose)
                    downstream.Shutdown(SocketShutdown.Send);
                using var reader = new StreamReader(stream, leaveOpen: true);
                var response = await reader.ReadToEndAsync(stop.Token);
                if (state == HlsDownstream.HalfClose)
                {
                    Require(response.Length == 0, "The proxy sent a response after treating downstream EOF as abandonment.");
                    Require(Volatile.Read(ref requests) == 1, "The proxy retried upstream after downstream EOF.");
                    Program.Log("PASS: send-side EOF ended the HLS request without retrying upstream.");
                }
                else
                {
                    Require(response.StartsWith("HTTP/1.1 200 OK\r\n", StringComparison.Ordinal) &&
                        response.Contains("#EXTM3U", StringComparison.Ordinal), "The open HLS request did not receive the retried playlist.");
                    Require(Volatile.Read(ref requests) == 2, "The open HLS request did not retry exactly once.");
                    Program.Log("PASS: open HLS request received its playlist after one retry.");
                }
            }
        }
        finally
        {
            await stop.CancelAsync();
            try { await serving; } catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        }
    }


    internal static void VerifyControlSocketReuse()
    {
        using var http = new HttpClient(new Wire("http://127.0.0.1:1", "control-reuse"));
        var api = new SiloApiClient(http);
        api.SetBaseUrl("https://control-reuse.fixture.invalid");
        api.SetProfile("first");
        using var auth = new AuthService(api, new AuthApi(api));
        var playback = new PlaybackApi(api);
        var catalog = new CatalogApi(api);
        using var manager = new PlaybackManager(playback, catalog, auth, api);
        using var service = new PlayerService(playback, catalog, auth, api,
            new SettingsService(Program.ResultDirectory), new SettingsApi(api));
        Set(service, "_playbackManager", manager);
        try
        {
            Set(manager, "_sessionId", "first-session");
            Call(service, "ConnectWebSocket");
            var original = Get(service, "_webSocket");
            Require(original != null, "The first playback load did not create a control socket.");
            for (var i = 0; i < 5; i++)
            {
                Call(service, "ConnectWebSocket");
                Require(ReferenceEquals(original, Get(service, "_webSocket")), "A same-session reload replaced the control socket.");
            }
            api.SetProfile("second");
            Call(service, "ConnectWebSocket");
            var rebound = Get(service, "_webSocket");
            Require(rebound != null && !ReferenceEquals(original, rebound), "The control socket retained the prior profile.");
            Set(manager, "_sessionId", "second-session");
            Call(service, "ConnectWebSocket");
            Require(!ReferenceEquals(rebound, Get(service, "_webSocket")), "The control socket retained the prior session.");
            Program.Log("PASS: one control socket through five same-session reloads; new socket on profile and session changes.");
        }
        finally
        {
            Call(service, "DisconnectWebSocket");
            Set(service, "_playbackManager", null);
            Set(manager, "_sessionId", null);
        }
    }
    internal static async Task RunAsync(Window owner)
    {
        if (owner.AppWindow.Presenter is OverlappedPresenter presenter) presenter.SetBorderAndTitleBar(false, false);
        owner.AppWindow.MoveAndResize(new RectInt32(-20000, -20000, 1280, 720));
        string[] scenarios = ["cover-reload", "menus-response", "menus-output", "pause-response", "pause-output",
            "superseding-seek", "owner-retirement", "navigation", "replan-error",
            "quality-response", "quality-output", "chapters-response", "chapters-output", "party-response", "party-output",
            "resume-response", "resume-output", "failed-pause-next-load", "audio-selection", "replacement-session", "room-toggle",
            "failed-load-recovery", "failed-load-toggle", "pause-audiobook",
            "failed-load-replan-audiobook", "failed-load-retry-audiobook", "idle-audiobook-timeout"];
        var selected = Environment.GetEnvironmentVariable("SILO_NATIVE_RELOAD_CASE");
        if (!string.IsNullOrEmpty(selected)) { Require(scenarios.Contains(selected), "Unknown scenario."); scenarios = [selected]; }
        var results = new List<object>(); var failures = new List<string>();
        foreach (var scenario in scenarios)
        {
            try { await CheckAsync(owner, scenario); Program.Log("PASS: actual transport reload " + scenario); results.Add(new { scenario, passed = true }); }
            catch (Exception error)
            {
                Program.Log("FAIL: actual transport reload " + scenario + ": " + error);
                failures.Add(scenario + ": " + error.Message); results.Add(new { scenario, passed = false, error = error.ToString() });
            }
        }
        await File.WriteAllTextAsync(Path.Combine(Program.ResultDirectory, "actual-reload-results.json"), JsonSerializer.Serialize(results, new JsonSerializerOptions { WriteIndented = true }));
        Require(failures.Count == 0, string.Join(Environment.NewLine, failures));
    }

    private static async Task CheckAsync(Window owner, string scenario)
    {
        using var media = new HeldMedia(); using var wire = new Wire(media.Origin, scenario); using var http = new HttpClient(wire);
        var api = new SiloApiClient(http); api.SetBaseUrl("https://reload.fixture.invalid"); api.SetProfile("synthetic");
        using var auth = new AuthService(api, new AuthApi(api)); var playback = new PlaybackApi(api); var catalog = new CatalogApi(api);
        if (scenario is "copy-backoff" or "copy-backoff-handoff" or "copy-backoff-sidecar" or "copy-ambiguous-backoff")
            typeof(PlaybackApi).GetProperty("DependencyRetryClock", Private)!.SetValue(playback, new HeldRetryClock(wire.BackoffStarted));
        using var service = new PlayerService(playback, catalog, auth, api,
            new SettingsService(Path.Combine(Program.ResultDirectory, scenario, "settings")), new SettingsApi(api));
        using var manager = new PlaybackManager(playback, catalog, auth, api);
        var version = new FileVersion { FileId = 42, Duration = 120, Chapters = [new() { Index = 0, Title = "Opening", StartSeconds = 0, EndSeconds = 30 }], AudioTracks = [
            new() { Language = "en", Codec = "aac", Channels = 2, Default = true }, new() { Language = "ja", Codec = "aac", Channels = 2 }] };
        if (scenario is "copy-audiobook" or "idle-audiobook-timeout")
        {
            manager.UseWatchDetail(new() { ContentId = "synthetic-reload", Type = "audiobook", Versions = [new() { FileId = 41, Duration = 600 }, version] });
            typeof(PlayerService).GetProperty("IsAudiobook")!.SetValue(service, true);
            Set(service, "_audiobookPartOffsetSeconds", 600d);
            Set(service, "_audiobookTotalDurationSeconds", 720d);
        }
        else
            manager.UseWatchDetail(new() { ContentId = "synthetic-reload", Type = "movie", Versions = [version, new() { FileId = 43, Duration = 120, AudioTracks = version.AudioTracks }] });
        await manager.StartSessionAsync(42, scenario == "idle-audiobook-timeout" ? 50 : 0, audioTrackIndex: 0);
        using var lifetime = new CancellationTokenSource(); using var video = new MpvVideoWindow(); using var mpv = new MpvPlayer();
        video.Create(WinRT.Interop.WindowNative.GetWindowHandle(owner)); video.Show();
        mpv.InitializeWithWindow(video.Hwnd); video.SetMpv(mpv); mpv.SetProperty("ao", "null"); mpv.SetProperty("loop-file", "inf");
        Set(service, "_mpv", mpv); Set(service, "_videoWindow", video); Set(service, "_playbackManager", manager); Set(service, "_playbackCts", lifetime);
        typeof(PlayerService).GetProperty("State")!.SetValue(service, PlayerState.Expanded);
        typeof(PlayerService).GetProperty("ContentId")!.SetValue(service, "synthetic-reload");
        typeof(PlayerService).GetProperty("Versions")!.SetValue(service, manager.WatchDetail!.Versions);
        if (scenario.StartsWith("copy-", StringComparison.Ordinal))
        {
            await CheckCopyAsync(api, service, manager, version, mpv, media, wire, lifetime, scenario);
            return;
        }
        Call(service, "WireMpvEvents");
        await ExerciseAsync(service, manager, version, mpv, media, wire, api, scenario);
    }
    private static async Task ExerciseAsync(PlayerService service, PlaybackManager manager, FileVersion version,
        MpvPlayer mpv, HeldMedia media, Wire wire, SiloApiClient api, string scenario)
    {
        var ready = Signal(); var queries = new ConcurrentDictionary<string, TaskCompletionSource<JsonElement>>();
        mpv.ScriptMessageReceived += message =>
        {
            if (message.Length > 0 && message[0] == "silo-actual-reload-ready") ready.TrySetResult();
            if (message.Length > 2 && message[0] == "silo-actual-reload-state" && queries.TryRemove(message[1], out var receiver))
            {
                try { using var json = JsonDocument.Parse(message[2]); receiver.TrySetResult(json.RootElement.Clone()); }
                catch (Exception error) { receiver.TrySetException(error); }
            }
        };
        var observer = Path.Combine(Program.ResultDirectory, "actual-reload-observer.lua");
        await File.WriteAllTextAsync(observer, await File.ReadAllTextAsync(Path.Combine(Program.AppDirectory, "libs", "mpv", "scripts", "silo-osc.lua")) + """

            mp.register_script_message('actual-reload-kind', function(kind) state.actual_reload_kind = kind end)
            mp.register_script_message('actual-reload-query', function(request)
                compute_layout()
                render_playback_wait()
                local r = state.layout["btn_" .. (state.actual_reload_kind or "audio")] or {}
                local wait = state.playback_wait_overlay and state.playback_wait_overlay.data or ''
                local full_frame = string.format('m 0 0 l %d 0 %d %d 0 %d', state.osd_width, state.osd_width, state.osd_height, state.osd_height)
                local badge = state.pause_indicator_overlay and state.pause_indicator_overlay.data or ''
                mp.commandv('script-message', 'silo-actual-reload-state', request, require('mp.utils').format_json({
                    loading=state.playback_loading or false, reloading=state.transport_reloading or false,
                    badge=#badge > 0, intent=tostring(state.transport_reload_paused),
                    black=wait:find(full_frame, 1, true) ~= nil, overlay=#wait > 10,
                    scope=state['native_' .. (state.actual_reload_kind or 'audio') .. '_scope'] or '', sequence=(state.native_menu_request or {}).sequence or 0,
                    x=r.cx or 0, y=r.cy or 0, width=r.w or 0}))
            end)
            mp.register_script_message('actual-reload-ensure-visible', function(request)
                show_osc()
                state.current_alpha = 1
                state.last_fade_time = mp.get_time()
                mp.commandv('script-message', 'silo-actual-reload-state', request, require('mp.utils').format_json({visible=true}))
            end)
            mp.commandv('script-message', 'silo-actual-reload-ready')
            """);
        Command(mpv, "load-script", observer); await ready.Task.WaitAsync(TimeSpan.FromSeconds(8));
        try
        {
            var idleAudiobook = scenario == "idle-audiobook-timeout";
            var prepare = (Task)Call(service, "PreparePlaybackTransportAsync", manager.CurrentSession, version, manager.StreamUrl, idleAudiobook ? 50d : 0d, CancellationToken.None)!;
            await prepare; var prepared = prepare.GetType().GetProperty("Result")!.GetValue(prepare);
            Call(service, "ApplyPreparedTransport", prepared); Call(service, "BeginOwnedMpvLoad", prepared, idleAudiobook, null, null);
            await media.Started(0).WaitAsync(TimeSpan.FromSeconds(8)); var startup = await Query("startup");
            Require(startup.GetProperty("loading").GetBoolean() && startup.GetProperty("black").GetBoolean() && !startup.GetProperty("reloading").GetBoolean(), "Actual first owned load lost its opaque first-frame cover.");
            media.Release(0);
            await Until(() => (bool)Get(service, "_sessionHasFramed")! && !service.IsLoading && Get(service, "_loadedMediaInitCts") == null, "First production output/initialization did not complete.");
            Call(service, "StopPlaybackStallWatchdog");
            if (idleAudiobook)
            {
                Require(mpv.IsPaused && Math.Abs(service.Position - 650) < .5, "The second part did not open paused at book second 650.");
                var idle = (ProgressiveRemuxIdleResume)Get(service, "_idleRemuxResume")!;
                idle.ResetPauseClock();
                idle.ObservePause(true, false, DateTimeOffset.UtcNow.AddSeconds(-61));
                wire.ReleaseFirst.TrySetResult();
                service.SetPaused(false);
                await media.Started(4).WaitAsync(TimeSpan.FromSeconds(8));
                var positions = wire.Positions.ToArray();
                Require(positions.Length == 4 && positions.Take(3).All(p => Math.Abs(p - 50) < .5) &&
                    Math.Abs(positions[3] - 48) < .5, "The timed-out seek or recovery used book time instead of part time.");
                Require(Math.Abs((double)Get(service, "_prematureEofRecoveryPosition")! - 648) < .5,
                    "Recovery bookkeeping lost the absolute book position.");
                media.Release(4);
                await Until(() => (bool)Get(service, "_transportHasFirstOutput")! && !service.IsLoading && !service.IsSwitchingContent &&
                    !mpv.IsPaused && !service.IsPaused && Math.Abs(service.Position - 648) < 1,
                    "The recovered part did not resume at the rewound book position.");
                return;
            }
            service.SetPaused(false);
            await Until(() => !mpv.IsPaused && !service.IsPaused, "Initial playing intent did not settle.");
            Call(service, "SendAudioTrackListToOsc");
            await UntilAsync(async () => (await Query("published")).GetProperty("scope").GetString()!.Length > 0, "Initial native menu scope did not publish.");
            await OpenAudio("baseline"); Call(Get(service, "_nativeMenu")!, "Input", "cancel");
            await Until(() => Get(service, "_nativeMenu") == null, "Baseline real menu failed to close.");
            await UntilAsync(async () => (await Query("closed")).GetProperty("sequence").GetInt64() == 0, "Baseline menu acknowledgement did not arrive.");
            var firstFile = (long)Get(service, "_playbackFileGeneration")!;
            if (scenario.EndsWith("-audiobook", StringComparison.Ordinal))
                typeof(PlayerService).GetProperty(nameof(PlayerService.IsAudiobook))!.SetValue(service, true);
            if (scenario.StartsWith("resume-", StringComparison.Ordinal))
            { service.SetPaused(true); await Until(() => mpv.IsPaused && service.IsPaused, "Initial pause did not settle."); }
            string? roomRequest = null;
            if (scenario == "room-toggle")
            {
                service.RoomTransportRequested += (command, _, _) => roomRequest = command;
                service.SetWatchTogetherPlayback(true); service.SetPaused(false);
                await Until(() => !mpv.IsPaused && !service.IsPaused, "Playing room did not settle.");
            }
            Task? audioSwitch = null;
            if (scenario == "replacement-session")
            {
                await (Task)Call(service, "SwitchVersionCoreAsync", manager.WatchDetail!.Versions[1], null)!;
                await media.Started(3).WaitAsync(TimeSpan.FromSeconds(8));
                var replacement = await Query("replacement-first-output-held");
                Require(replacement.GetProperty("loading").GetBoolean() && replacement.GetProperty("black").GetBoolean() && !replacement.GetProperty("reloading").GetBoolean(), "A new session inherited the former session's framed state.");
                Require(!(bool)Get(service, "_sessionHasFramed")!, "New session was already marked framed.");
                // A late first-output callback while this load has not FILE_LOADED
                // must not attribute the previous transport's frame to the new session.
                ((Action)Get(service, "_mpvPlaybackRestartedHandler")!)();
                Require(!(bool)Get(service, "_sessionHasFramed")!, "Retired output attributed a frame to the replacement session.");
                media.Release(3);
                await Until(() => (bool)Get(service, "_sessionHasFramed")! && !service.IsLoading, "Replacement first output did not frame.");
                return;
            }
            if (scenario == "audio-selection") audioSwitch = (Task)Call(service, "SwitchAudioTrackCoreAsync", 1, null)!;
            else service.SeekTo(10);
            await wire.FirstStarted.Task.WaitAsync(TimeSpan.FromSeconds(8));
            Require(service.IsLoading && (bool)Get(service, "_switchingContent")!, "Public remux seek bypassed the actual replan busy path.");
            var held = await Query("held-response");
            // A seek replan owns the spinner for its whole round trip; an audio change claims it at load submission.
            Require(scenario == "audio-selection" || (held.GetProperty("reloading").GetBoolean() && !held.GetProperty("loading").GetBoolean() && !held.GetProperty("black").GetBoolean() && held.GetProperty("overlay").GetBoolean()), "Framed production seek showed no transparent spinner while its replan response was held.");
            if (scenario == "menus-response") await OpenAudio("held-response");
            if (scenario.EndsWith("-response", StringComparison.Ordinal) && scenario is not "menus-response" and not "pause-response" and not "resume-response") await OpenControl(scenario.Split('-')[0], "held-response");
            if (scenario == "audio-selection") await OpenAudio("held-audio-change");
            if (scenario == "resume-response") { service.SetPaused(false); await Until(() => !mpv.IsPaused, "Resume during response did not apply."); }
            if (scenario == "failed-pause-next-load") service.SetPaused(true);
            if (scenario == "pause-response") { service.SetPaused(true); await Until(() => mpv.IsPaused && service.IsPaused, "Pause during replan did not apply."); }
            if (scenario == "superseding-seek") service.SeekTo(20);
            if (scenario == "owner-retirement") api.SetProfile("replacement-synthetic");
            Task? close = scenario == "navigation" ? service.CloseAsync() : null;
            wire.FailFirst = scenario is "replan-error" or "failed-pause-next-load"; wire.ReleaseFirst.TrySetResult();
            if (scenario is "navigation" or "owner-retirement" or "replan-error")
            {
                if (close != null) await close.WaitAsync(TimeSpan.FromSeconds(8));
                await Until(() => Get(service, "_seekRestartCts") == null, "Retired/failed replan did not drain.");
                Require((long)Get(service, "_playbackFileGeneration")! == firstFile, "Retired/failed response started an obsolete native load.");
                var retired = await Query("retired-or-failed");
                Require(!retired.GetProperty("loading").GetBoolean() && !retired.GetProperty("reloading").GetBoolean(), "Retired/failed replan leaked loading state.");
                if (scenario == "navigation") Require(service.State == PlayerState.Idle, "Actual CloseAsync did not retire playback.");
                return;
            }
            if (scenario == "failed-pause-next-load")
            {
                await Until(() => Get(service, "_seekRestartCts") == null, "Failed seek did not drain.");
                service.SetPaused(false); await Until(() => !mpv.IsPaused && !service.IsPaused, "Resume after failed request did not settle.");
                service.SeekTo(20);
            }
            var outputId = scenario is "superseding-seek" or "failed-pause-next-load" ? 2 : 1;
            await media.Started(outputId).WaitAsync(TimeSpan.FromSeconds(8));
            if (scenario == "superseding-seek")
            {
                Require(wire.Positions.SequenceEqual(new[] { 10d, 20d }), "Latest public seek lost its canonical position.");
                Require(!media.WasStarted(1), "Superseded replan started its obsolete media transport.");
            }
            var reload = await Query("held-output");
            Require(reload.GetProperty("reloading").GetBoolean() && !reload.GetProperty("loading").GetBoolean() && !reload.GetProperty("black").GetBoolean() && reload.GetProperty("overlay").GetBoolean(), "Framed production seek did not show a transparent spinner while output was held.");
            // The load freeze is not a viewer pause: no Play badge under the spinner, and the transport shows what the load restores.
            Require(!reload.GetProperty("badge").GetBoolean(), "Framed production reload drew the paused Play badge under its spinner.");
            Require(Get(service, "_restorePausedAfterLoad") is bool restores && reload.GetProperty("intent").GetString() == (restores ? "true" : "false"),
                "Framed production reload presented the load freeze instead of the pause state its load restores.");
            if (service.IsAudiobook)
            {
                await Until(() => mpv.IsPaused && service.IsPaused, "Audiobook load freeze did not reach the native pause handler.");
                var slot = typeof(SiloPlayer.App).GetField("_services", BindingFlags.Static | BindingFlags.NonPublic)!;
                var previous = slot.GetValue(null);
                using var services = new ServiceCollection().AddSingleton(service)
                    .AddSingleton((SettingsService)Get(service, "_settingsService")!).BuildServiceProvider();
                SiloPlayer.Controls.MiniPlayerBar? bar = null;
                try
                {
                    slot.SetValue(null, services);
                    bar = new SiloPlayer.Controls.MiniPlayerBar();
                    bar.Activate();
                    var button = (Button)bar.FindName("AudiobookPlayPauseButton");
                    var icon = (FontIcon)bar.FindName("AudiobookPlayPauseIcon");
                    Require(!service.IsAudiobookPaused && icon.Glyph == "\uE769" && AutomationProperties.GetName(button) ==
                        AppStrings.Get("web.audiobooks.player.pause", fallback: "Pause"), "The audiobook button presented the load freeze as Play.");
                    if (scenario is "failed-load-replan-audiobook" or "failed-load-retry-audiobook")
                    {
                        var nativeChange = Signal();
                        void OnNativePause(bool _) => nativeChange.TrySetResult();
                        mpv.PauseChanged += OnNativePause;
                        try
                        {
                            media.Fail(outputId);
                            await wire.RecoveryStarted.Task.WaitAsync(TimeSpan.FromSeconds(8));
                            Require(!service.IsAudiobookPaused && icon.Glyph == "\uE769", "Recovery exposed the load freeze as Play.");
                            wire.ReleaseRecovery.TrySetResult();
                            if (scenario == "failed-load-retry-audiobook")
                            {
                                await media.Started(2).WaitAsync(TimeSpan.FromSeconds(8));
                                Require(!service.IsAudiobookPaused && icon.Glyph == "\uE769", "The retry lost the playing intent.");
                                media.Fail(2);
                            }
                            await Until(() => Get(service, "_playbackTerminalState") != null && !service.IsLoading &&
                                service.IsAudiobookPaused && icon.Glyph == "\uE768" && AutomationProperties.GetName(button) ==
                                AppStrings.Get("web.audiobooks.player.play", fallback: "Play"), "Failed recovery left the audiobook button showing Pause.");
                            Require(mpv.IsPaused && !nativeChange.Task.IsCompleted, "The audiobook failure did not stay natively paused.");
                            return;
                        }
                        finally { mpv.PauseChanged -= OnNativePause; }
                    }
                    Call(bar, "PlayPause_Click", button, null);
                    await Until(() => service.IsAudiobookPaused && icon.Glyph == "\uE768" && AutomationProperties.GetName(button) ==
                        AppStrings.Get("web.audiobooks.player.play", fallback: "Play"), "Pause did not refresh the audiobook button while mpv was frozen.");
                }
                finally { slot.SetValue(null, previous); bar?.Deactivate(); }
            }
            if (scenario == "room-toggle")
            {
                // The freeze has paused mpv, yet the room is playing and its transport shows Pause.
                await Until(() => mpv.IsPaused && service.IsPaused, "Load freeze did not pause the room's native player.");
                Require(reload.GetProperty("intent").GetString() == "false", "Framed room reload did not present the room's playing state.");
                service.RequestUserPauseToggle();
                Require(roomRequest == "pause", "Room pause toggle during a framed reload followed the load freeze instead of the room's playing state.");
            }
            if (scenario.StartsWith("failed-load-", StringComparison.Ordinal))
            {
                // The held load fails before FILE_LOADED. Its freeze keeps mpv paused while recovery replans,
                // yet the transport shows, toggles and restores the playing state that load would have restored.
                await Until(() => mpv.IsPaused, "Load freeze did not pause the native player.");
                // Let libmpv observe one real failure; injecting the handler while HTTP stays live double-reports it.
                media.Fail(outputId);
                await wire.RecoveryStarted.Task.WaitAsync(TimeSpan.FromSeconds(8));
                var recovering = await Query("held-recovery");
                Require(recovering.GetProperty("reloading").GetBoolean() && !recovering.GetProperty("black").GetBoolean() && recovering.GetProperty("intent").GetString() == "false",
                    "Recovery of a failed framed load presented the load freeze instead of its playing state.");
                if (scenario == "failed-load-toggle")
                {
                    service.RequestUserPauseToggle();
                    Require((await Query("recovery-toggle")).GetProperty("intent").GetString() == "true", "Pause toggle during recovery of a failed framed load followed the load freeze.");
                }
                wire.ReleaseRecovery.TrySetResult(); outputId = 2;
                await media.Started(outputId).WaitAsync(TimeSpan.FromSeconds(8));
                var restoredPause = Get(service, "_restorePausedAfterLoad");
                Require(restoredPause is bool recovers && recovers == (scenario == "failed-load-toggle"),
                    $"Recovery load does not restore the pause state its replan presented (restored={restoredPause ?? "unset"}).");
            }
            if (scenario == "menus-output") await OpenAudio("held-output");
            if (scenario.EndsWith("-output", StringComparison.Ordinal) && scenario is not "menus-output" and not "pause-output" and not "resume-output") await OpenControl(scenario.Split('-')[0], "held-output");
            if (scenario == "resume-output") { service.SetPaused(false); await Until(() => !mpv.IsPaused, "Resume awaiting output did not apply."); }
            if (scenario == "pause-output") { service.SetPaused(true); await Until(() => mpv.IsPaused && service.IsPaused, "Pause awaiting output did not settle."); }
            media.Release(outputId);
            await Until(() => (bool)Get(service, "_transportHasFirstOutput")! && !service.IsLoading && Get(service, "_loadedMediaInitCts") == null, "Continuing production output did not complete.");
            Call(service, "StopPlaybackStallWatchdog"); var cleared = await Query("next-frame");
            Require(!cleared.GetProperty("loading").GetBoolean() && !cleared.GetProperty("reloading").GetBoolean() && !cleared.GetProperty("overlay").GetBoolean(), "Next actual frame did not clear the spinner.");
            if (scenario.StartsWith("pause-", StringComparison.Ordinal)) Require(mpv.IsPaused && service.IsPaused, "Latest viewer pause was overwritten by continuing reload initialization.");
            if (scenario.StartsWith("resume-", StringComparison.Ordinal) || scenario == "failed-pause-next-load") Require(!mpv.IsPaused && !service.IsPaused, "Latest explicit resume was overwritten by a prior pause.");
            if (scenario == "failed-load-toggle") Require(mpv.IsPaused && service.IsPaused, "Pause chosen during recovery of a failed framed load was not restored.");
            if (scenario == "failed-load-recovery") Require(!mpv.IsPaused && !service.IsPaused, "Recovery of a failed framed load restored the load freeze instead of playback.");
            if (scenario == "audio-selection")
            {
                await audioSwitch!;
                await Until(() => Get(service, "_nativeMenu") == null, "Accepted audio selection left the reopened menu's obsolete current row alive.");
                await OpenAudio("accepted-audio");
                var choices = (System.Collections.IEnumerable)Get(Get(service, "_nativeMenu")!, "_choices")!;
                var current = choices.Cast<object>().Single(row => (bool)row.GetType().GetProperty("IsCurrent")!.GetValue(row)!);
                Require((string)current.GetType().GetProperty("Id")!.GetValue(current)! == "1", "Reopened Audio menu did not reflect the accepted selection.");
            }
            // A failed load is followed by exactly one recovery load.
            Require((long)Get(service, "_playbackFileGeneration")! == firstFile + (scenario.StartsWith("failed-load-", StringComparison.Ordinal) ? 2 : 1), "Seek loaded more than the latest owned transport.");
        }
        finally
        {
            wire.ReleaseFirst.TrySetResult(); wire.ReleaseRecovery.TrySetResult(); media.ReleaseAll(); Call(service, "CancelPendingTransportRestarts");
            Call(service, "CancelPendingFileLoadTimeout"); Call(service, "CancelPendingLoadedMediaInitialization");
            Call(service, "StopPlaybackStallWatchdog"); Call(service, "RetireNativeMenus"); Call(service, "UnwireMpvEvents");
            Set(service, "_mpv", null); Set(service, "_videoWindow", null); Set(service, "_playbackManager", null);
        }
        async Task<JsonElement> Query(string label)
        {
            var request = Guid.NewGuid().ToString("N"); var receiver = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
            queries[request] = receiver; mpv.SendScriptMessage("actual-reload-query", request);
            var result = await receiver.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await File.AppendAllTextAsync(Path.Combine(Program.ResultDirectory, scenario + "-observations.jsonl"), JsonSerializer.Serialize(new { label, lua = result, service.IsLoading, service.IsPaused, mpvPaused = mpv.IsPaused, framed = Get(service, "_sessionHasFramed"), file = Get(service, "_playbackFileGeneration") }) + "\n");
            return result;
        }
        async Task EnsureOscVisible()
        {
            var request = Guid.NewGuid().ToString("N"); var receiver = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
            queries[request] = receiver; mpv.SendScriptMessage("actual-reload-ensure-visible", request);
            await receiver.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
        async Task OpenControl(string kind, string label)
        {
            var slot = typeof(SiloPlayer.App).GetField("_services", BindingFlags.Static | BindingFlags.NonPublic)!;
            var previous = slot.GetValue(null);
            using var services = new ServiceCollection().AddSingleton(api).AddSingleton(service)
                .AddSingleton((AuthService)Get(service, "_authService")!).AddSingleton<WatchTogetherCoordinator>().BuildServiceProvider();
            WatchTogetherCoordinator? coordinator = null;
            using var room = new WatchTogetherRoomViewModel(new PlaybackApi(api), api)
            { RoomId = "reload-room", RoomToken = "fixture", ConnectionState = "connected", Room = new()
                { RoomId = "reload-room", Code = "TEST", Phase = "lobby", SelectedContentId = "different-content", SelfCanManageRoom = true } };
            try
            {
                if (kind == "party")
                {
                    slot.SetValue(null, services); coordinator = services.GetRequiredService<WatchTogetherCoordinator>();
                    coordinator.SetActiveRoom(room); ((DispatcherTimer)Get(coordinator, "_timer")!).Stop();
                }
                Call(service, "SendQualityInfoToOsc"); Call(service, "SendChapterListToOsc"); Call(service, "PublishNativeMenuScopes");
                mpv.SendScriptMessage("actual-reload-kind", kind);
                await UntilAsync(async () => (await Query(kind + "-scope")).GetProperty("scope").GetString()!.Length > 0, "Missing " + kind + " scope.");
                var geometry = await Query(kind + "-geometry"); Require(geometry.GetProperty("width").GetDouble() > 0, "Missing actual " + kind + " opener geometry.");
                var x = geometry.GetProperty("x").GetDouble().ToString(CultureInfo.InvariantCulture);
                var y = geometry.GetProperty("y").GetDouble().ToString(CultureInfo.InvariantCulture);
                await EnsureOscVisible(); mpv.SendScriptMessage("osc-mouse-move", x, y);
                mpv.SendScriptMessage("osc-mouse-down", x, y); mpv.SendScriptMessage("osc-mouse-up", x, y); mpv.SendScriptMessage("osc-video-click", x, y);
                await Until(() => Get(service, "_nativeMenu") is { } menu && ((ListView)Get(menu, "_list")!).XamlRoot != null, "Actual OSC " + kind + " menu rejected the " + label + " continuing reload.");
                Call(Get(service, "_nativeMenu")!, "Input", "cancel");
                await Until(() => Get(service, "_nativeMenu") == null, "Control menu failed to close.");
                await UntilAsync(async () => (await Query("control-ack")).GetProperty("sequence").GetInt64() == 0, "Control menu close acknowledgement missing.");
            }
            finally { coordinator?.ClearActiveRoom(); slot.SetValue(null, previous); mpv.SendScriptMessage("actual-reload-kind", "audio"); }
        }
        async Task OpenAudio(string label)
        {
            var ownerToken = Get(service, "_nativeMenuOwner") is { } ownerObj
                ? (string?)ownerObj.GetType().GetProperty("Token")!.GetValue(ownerObj) ?? "" : "";
            await UntilAsync(async () => (await Query("scope-" + label)).GetProperty("scope").GetString() == ownerToken,
                "Lua native audio scope did not settle to the current C# owner token during " + label + ".");
            var geometry = await Query("menu-" + label); Require(geometry.GetProperty("width").GetDouble() > 0, "Actual Audio opener has no layout.");
            var horizontal = geometry.GetProperty("x").GetDouble().ToString(CultureInfo.InvariantCulture); var vertical = geometry.GetProperty("y").GetDouble().ToString(CultureInfo.InvariantCulture);
            await EnsureOscVisible(); mpv.SendScriptMessage("osc-mouse-move", horizontal, vertical);
            mpv.SendScriptMessage("osc-mouse-down", horizontal, vertical); mpv.SendScriptMessage("osc-mouse-up", horizontal, vertical); mpv.SendScriptMessage("osc-video-click", horizontal, vertical);
            await Until(() => Get(service, "_nativeMenu") is { } menu && ((ListView)Get(menu, "_list")!).XamlRoot != null, "Actual OSC Audio gesture could not open a usable native menu during " + label + ".");
            Require(((ListView)Get(Get(service, "_nativeMenu")!, "_list")!).Items.Count == 2, "Real Audio menu lost its synthetic inventory.");
            if (!label.StartsWith("held-", StringComparison.Ordinal)) return;
            // A continuing reload must say why a track cannot be chosen, never drop the pick silently.
            var audioRows = ((System.Collections.IEnumerable)Get(Get(service, "_nativeMenu")!, "_choices")!).Cast<object>().ToArray();
            Require(audioRows.All(choice => !(bool)choice.GetType().GetProperty("IsEnabled")!.GetValue(choice)! &&
                ((string)choice.GetType().GetProperty("DisabledReason")!.GetValue(choice)!).Length > 0),
                "Audio rows stayed selectable without a reason during " + label + ".");
        }
    }
    private sealed class Wire(string origin, string scenario) : HttpMessageHandler
    {
        internal readonly TaskCompletionSource FirstStarted = Signal(); internal readonly TaskCompletionSource ReleaseFirst = Signal();
        internal readonly TaskCompletionSource BackoffStarted = Signal();
        internal readonly TaskCompletionSource SecondStarted = Signal(); internal readonly TaskCompletionSource ReleaseSecond = Signal();
        internal int SubtitleSaves;
        internal readonly TaskCompletionSource SubtitleSaveStarted = Signal(), ReleaseSubtitleSave = Signal();
        internal readonly TaskCompletionSource RecoveryStarted = Signal(); internal readonly TaskCompletionSource ReleaseRecovery = Signal();
        internal readonly ConcurrentQueue<double> Positions = new(); internal bool FailFirst; private int _replans; private int _starts;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Require(request.RequestUri?.Host == "reload.fixture.invalid", "Synthetic API attempted external networking."); var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Put && path.Contains("/subtitle-prefs/"))
            {
                if (scenario == "copy-short-transcode-refusal-off")
                {
                    SubtitleSaveStarted.TrySetResult();
                    await ReleaseSubtitleSave.Task.WaitAsync(ct);
                }
                Interlocked.Increment(ref SubtitleSaves);
            }
            if (path.EndsWith("/capabilities")) return Json("""{"allowed":true,"state":"available","protocol_versions":[3],"features":["fixed_media_file_v1"],"installation_id":"11111111-1111-4111-8111-111111111111"}""");
            if (path.Contains("/settings/")) return new(HttpStatusCode.NotFound) { Content = new StringContent("{}") };
            if (!path.EndsWith("/start") && !path.EndsWith("/replan")) return Json("""{"outcome":"applied"}""");
            var attempt = 0; var position = scenario == "idle-audiobook-timeout" ? 50d : 0d;
            if (path.EndsWith("/replan"))
            {
                using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct)); position = body.RootElement.GetProperty("position_seconds").GetDouble(); Positions.Enqueue(position);
                attempt = Interlocked.Increment(ref _replans);
                if (attempt == 1) { FirstStarted.TrySetResult(); await ReleaseFirst.Task; if (FailFirst) return new(HttpStatusCode.InternalServerError) { Content = new StringContent("{}") }; }
                if (scenario == "copy-audio-lost")
                {
                    // The first audio request committed; its reply and both replays are lost.
                    var operation = body.RootElement.GetProperty("operation").GetString();
                    if (operation == "track_change") throw new HttpRequestException("Lost audio replacement response.");
                    Require(operation == "seek_reanchor", "Expected a seek after the audio replan.");
                }
                if (scenario == "idle-audiobook-timeout")
                {
                    var operation = body.RootElement.GetProperty("operation").GetString();
                    if (operation == "seek_reanchor") throw new TaskCanceledException("Replan delivery timed out.", new TimeoutException());
                    Require(operation == "failure_recovery", "The idle timeout did not trigger failure recovery.");
                }
                if (attempt == 2 && scenario == "copy-backoff-sidecar") { SecondStarted.TrySetResult(); await ReleaseSecond.Task; }
                // Recovery of the failed load is the second replan; hold it so the fixture can act during its round trip.
                if (attempt == 2 && scenario.StartsWith("failed-load-", StringComparison.Ordinal)) { RecoveryStarted.TrySetResult(); await ReleaseRecovery.Task; }
                if (attempt == 2 && scenario == "failed-load-replan-audiobook") throw new InvalidOperationException("Fixture recovery replan failed.");
            }
            if (scenario.StartsWith("copy-", StringComparison.Ordinal))
            {
                if (scenario == "copy-timeout" && position == 42)
                    throw new TaskCanceledException("Replan delivery timed out.", new TimeoutException());
                if (attempt == 1 && scenario is ("copy-ambiguous" or "copy-ambiguous-rate" or "copy-ambiguous-backoff"))
                    throw new HttpRequestException("Lost replan response.");
                if (attempt > 0 && scenario is ("copy-rate" or "copy-rate-handoff" or "copy-ambiguous-rate" or "copy-audio-rate" or "copy-audio-lost" or "copy-short-transcode-refusal" or "copy-short-transcode-refusal-off"))
                    return new(HttpStatusCode.TooManyRequests)
                    {
                        Headers = { RetryAfter = new(TimeSpan.FromSeconds(1)) },
                        Content = new StringContent("""{"type":"https://siloserver.org/docs/api/v2/problems/rate_limited","title":"Rate limited","status":429,"detail":"Too many requests; retry after the Retry-After delay.","instance":"urn:silo:request:fixture"}""",
                            Encoding.UTF8, "application/problem+json"),
                    };
                if (attempt > 0 && position == 42 && scenario is ("copy-dependency" or "copy-ambiguous" or "copy-backoff" or "copy-backoff-handoff" or "copy-backoff-sidecar" or "copy-ambiguous-backoff"))
                {
                    return new(HttpStatusCode.ServiceUnavailable)
                    {
                        Headers = { RetryAfter = new(TimeSpan.FromSeconds(1)) },
                        Content = new StringContent("""{"type":"https://siloserver.org/docs/api/v2/problems/dependency_unavailable","title":"Dependency unavailable","status":503,"detail":"Playback is temporarily unavailable.","instance":"urn:silo:request:fixture"}""",
                            Encoding.UTF8, "application/problem+json"),
                    };
                }
                if (attempt == 3 || (attempt == 1 && scenario is ("copy-refused" or "copy-refused-handoff")) ||
                    (attempt == 2 && scenario == "copy-backoff-sidecar"))
                    return Json("""{"protocol_version":3,"outcome":"adaptation_unavailable","terminal":{"reason":"seek_reanchor_intent_mismatch","retryable":false}}""");
                return attempt > 1
                    ? new(HttpStatusCode.InternalServerError) { Content = new StringContent("{}") }
                    : Json(CopyDecision(origin, scenario, attempt, position));
            }
            var sessionId = "reload-session"; var fileId = 42; var audio = scenario == "audio-selection" && attempt > 0 ? 1 : 0;
            if (path.EndsWith("/start") && Interlocked.Increment(ref _starts) > 1)
            { sessionId = "replacement-session"; attempt = 3; fileId = 43; }
            return Json(JsonSerializer.Serialize(new { protocol_version = 3, outcome = "playable", session_id = sessionId, playback_plan = new {
                plan_id = "reload-plan-" + attempt, plan_attempt_key = "synthetic-" + attempt, session_id = sessionId, effective_media_file_id = fileId, delivery = "server_remux_progressive",
                stream = new { url = origin + "/" + attempt + ".y4m" }, timeline = new { can_seek_anywhere = false, timeline_offset_seconds = position }, source = new { duration_seconds = 120 },
                selected_tracks = new { audio = new { id = $"file:{fileId}:audio:{audio}", index = audio }, subtitle = (object?)null }, subtitle = new { mode = "off", inventory = Array.Empty<object>() } } }));
        }
        private static HttpResponseMessage Json(string value) => new(HttpStatusCode.OK) { Content = new StringContent(value, Encoding.UTF8, "application/json") };
    }
    private sealed class HeldMedia : IDisposable
    {
        private readonly HttpListener _listener = new(); private readonly ConcurrentDictionary<int, TaskCompletionSource> _started = new();
        private readonly ConcurrentDictionary<int, TaskCompletionSource> _release = new(); private readonly byte[] _bytes;
        private readonly ConcurrentDictionary<int, bool> _failures = new();
        internal readonly TaskCompletionSource ReplacementStarted = Signal(); internal readonly TaskCompletionSource ReleaseReplacement = Signal();
        internal readonly TaskCompletionSource SidecarStarted = Signal(); internal readonly TaskCompletionSource ReleaseSidecar = Signal();
        internal bool InterruptSegment;
        internal int SegmentRequests;
        internal readonly TaskCompletionSource SegmentResumed = Signal();
        internal string Origin { get; }
        internal HeldMedia()
        {
            using var clip = new MemoryStream(); clip.Write(Encoding.ASCII.GetBytes("YUV4MPEG2 W160 H90 F30:1 Ip A1:1 C420jpeg\n"));
            var pixels = new byte[160 * 90 * 3 / 2]; Array.Fill(pixels, (byte)128);
            for (var frame = 0; frame < 900; frame++) { Array.Fill(pixels, (byte)(32 + frame % 100), 0, 160 * 90); clip.Write(Encoding.ASCII.GetBytes("FRAME\n")); clip.Write(pixels); }
            _bytes = clip.ToArray(); var reserve = new TcpListener(IPAddress.Loopback, 0); reserve.Start(); var port = ((IPEndPoint)reserve.LocalEndpoint).Port; reserve.Stop();
            Origin = "http://127.0.0.1:" + port; _listener.Prefixes.Add(Origin + "/"); _listener.Start(); _ = Task.Run(AcceptAsync);
        }
        internal Task Started(int attempt) => _started.GetOrAdd(attempt, _ => Signal()).Task;
        internal bool WasStarted(int attempt) => _started.TryGetValue(attempt, out var started) && started.Task.IsCompleted;
        internal void Release(int attempt) => _release.GetOrAdd(attempt, _ => Signal()).TrySetResult();
        internal void Fail(int attempt) { _failures[attempt] = true; Release(attempt); }
        internal void ReleaseAll() { for (var attempt = 0; attempt < 8; attempt++) Release(attempt); }
        private async Task AcceptAsync()
        {
            while (_listener.IsListening)
            {
                HttpListenerContext context; try { context = await _listener.GetContextAsync(); } catch (Exception) when (!_listener.IsListening) { break; }
                _ = RespondAsync(context);
            }
        }
        private async Task RespondAsync(HttpListenerContext context)
        {
            try
            {
                if (context.Request.Url!.AbsolutePath == "/replacement.m3u8")
                {
                    ReplacementStarted.TrySetResult();
                    await ReleaseReplacement.Task;
                    await ServeCopyAsync(context);
                    return;
                }
                if (context.Request.Url.AbsolutePath == "/api/v2/stream/copy-session/subtitles/0.vtt")
                {
                    SidecarStarted.TrySetResult();
                    await ReleaseSidecar.Task;
                    var captions = Encoding.UTF8.GetBytes("WEBVTT\n\n00:00:00.000 --> 00:00:50.000\nCaption\n\n");
                    context.Response.ContentType = "text/vtt";
                    context.Response.ContentLength64 = captions.Length;
                    await context.Response.OutputStream.WriteAsync(captions);
                    context.Response.Close();
                    return;
                }
                if (context.Request.Url.AbsolutePath is "/copy.m3u8" or "/video.m3u8" or "/short.m3u8" ||
                    context.Request.Url.AbsolutePath.EndsWith(".aac", StringComparison.Ordinal) ||
                    context.Request.Url.AbsolutePath.EndsWith(".ts", StringComparison.Ordinal))
                {
                    if (int.TryParse(Path.GetFileNameWithoutExtension(context.Request.Url.AbsolutePath),
                            CultureInfo.InvariantCulture, out var segment))
                        _started.GetOrAdd(segment, _ => Signal()).TrySetResult();
                    await ServeCopyAsync(context, this);
                    return;
                }
                var attempt = int.Parse(Path.GetFileNameWithoutExtension(context.Request.Url!.AbsolutePath), CultureInfo.InvariantCulture); _started.GetOrAdd(attempt, _ => Signal()).TrySetResult();
                await _release.GetOrAdd(attempt, _ => Signal()).Task;
                if (_failures.ContainsKey(attempt))
                {
                    context.Response.StatusCode = (int)HttpStatusCode.ServiceUnavailable;
                    context.Response.ContentLength64 = 0;
                    context.Response.Close();
                    return;
                }
                context.Response.ContentType = "application/octet-stream"; context.Response.ContentLength64 = _bytes.Length;
                if (context.Request.HttpMethod != "HEAD") await context.Response.OutputStream.WriteAsync(_bytes); context.Response.Close();
            }
            catch (Exception error) when (error is HttpListenerException or ObjectDisposedException or IOException) { }
        }
        public void Dispose() { ReleaseAll(); _listener.Close(); }
    }
    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static object? Get(object target, string name)
    {
        for (var type = target.GetType(); type != null; type = type.BaseType)
            if (type.GetField(name, Private | BindingFlags.DeclaredOnly) is { } field) return field.GetValue(target);
            else if (type.GetProperty(name, Private | BindingFlags.DeclaredOnly) is { } property) return property.GetValue(target);
        throw new MissingFieldException(target.GetType().FullName, name);
    }
    private static void Set(object target, string name, object? value) => target.GetType().GetField(name, Private)!.SetValue(target, value);
    private static object? Call(object target, string name, params object?[] args)
    {
        for (var type = target.GetType(); type != null; type = type.BaseType)
            if (type.GetMethod(name, Private | BindingFlags.DeclaredOnly) is { } method) return method.Invoke(target, args);
        throw new MissingMethodException(target.GetType().FullName, name);
    }
    private static void Command(MpvPlayer player, params string[] args) => Require(Call(player, "Command", (object)args) is true, "Native command failed: " + args[0]);
    private static void Require(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
    private static async Task Until(Func<bool> condition, string message)
    {
        for (var attempt = 0; attempt < 200 && !condition(); attempt++) await Task.Delay(25); Require(condition(), message);
    }
    private static async Task UntilAsync(Func<Task<bool>> condition, string message)
    {
        for (var attempt = 0; attempt < 100; attempt++) { if (await condition()) return; await Task.Delay(25); } throw new InvalidOperationException(message);
    }
}
