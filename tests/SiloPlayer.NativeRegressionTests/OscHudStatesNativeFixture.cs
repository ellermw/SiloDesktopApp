using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using SiloPlayer.Player;
using SiloPlayer.Services;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Services;
using Windows.Graphics;
using Windows.Graphics.Imaging;
using Windows.Storage;

internal static partial class OscHudStatesNativeFixture
{
    private sealed class VideoHost : IAsyncDisposable
    {
        internal MpvVideoWindow Video { get; } = new();
        internal MpvPlayer Player { get; } = new();

        public async ValueTask DisposeAsync()
        {
            Player.Dispose();
            await Player.NativeCleanupCompletion.WaitAsync(TimeSpan.FromSeconds(15));
            Video.Dispose();
        }
    }

    internal static async Task VerifyInputBindingsAsync(Window owner)
    {
        await using var host = new VideoHost();
        var (video, player) = (host.Video, host.Player);
        video.Create(WinRT.Interop.WindowNative.GetWindowHandle(owner));
        player.InitializeWithWindow(video.Hwnd);
        video.SetMpv(player);
        var bindings = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var intents = new ConcurrentQueue<string>();
        player.ScriptMessageReceived += message =>
        {
            if (message.Length == 2 && message[0] == "silo-input-bindings") bindings.TrySetResult(message[1]);
            else if (message.Length > 0) intents.Enqueue(message[0]);
        };
        var script = Path.Combine(Program.AppDirectory, "libs", "mpv", "scripts", "silo-osc.lua");
        var observer = Path.Combine(Program.ResultDirectory, "osc-input-bindings.lua");
        await File.WriteAllTextAsync(observer, await File.ReadAllTextAsync(script) + """

            mp.flush_keybindings()
            mp.commandv('script-message', 'silo-input-bindings',
                require('mp.utils').format_json(mp.get_property_native('input-bindings')))
            """);
        Command(player, "load-script", observer);
        using var inventory = JsonDocument.Parse(await bindings.Task.WaitAsync(TimeSpan.FromSeconds(8)));
        // WinUI handles the audiobook accelerators (Space/K, arrows, M/N/P/E,
        // Escape) before the popup path. The popup additionally maps controller
        // A and directions to script messages and B to the OSC Escape binding.
        string[] oscKeys = ["n", "N", "i", "I", "z", "x", "m", "M", "k", "K", "c", "C", "j", "J", "f", "F", "p", "P",
            "LEFT", "RIGHT", "UP", "DOWN", "HOME", "END", "ENTER", "TAB", "ESC", "SPACE",
            "PGUP", "PGDWN", "l", "L", "MOUSE_MOVE", "MOUSE_ENTER", "MOUSE_LEAVE", "MBTN_LEFT_DBL", "MBTN_RIGHT", "WHEEL_UP", "WHEEL_DOWN"];
        var registered = inventory.RootElement.EnumerateArray()
            .Where(binding => binding.GetProperty("cmd").GetString()!.Contains("osc_input_bindings/silo-", StringComparison.Ordinal))
            .Select(binding => binding.GetProperty("key").GetString()).ToHashSet();
        Require(oscKeys.All(registered.Contains), "Missing OSC bindings: " + string.Join(", ", oscKeys.Where(key => !registered.Contains(key))));
        Program.Log($"PASS: all {oscKeys.Length} OSC keyboard and mouse bindings are registered.");
        var clip = Path.Combine(Program.ResultDirectory, "input-bindings.y4m");
        GenerateClip(clip, 48, 300);
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        player.PlaybackRestarted += () => ready.TrySetResult();
        Command(player, "loadfile", clip);
        await ready.Task.WaitAsync(TimeSpan.FromSeconds(10));

        void Key(int vk) => SendMessageW(video.Hwnd, 0x0100 /* WM_KEYDOWN */, new IntPtr(vk), IntPtr.Zero);
        var contrast = player.GetPropertyDouble("contrast");
        var volume = player.GetPropertyDouble("volume");
        var subtitleVisibility = player.GetPropertyFlag("sub-visibility");
        foreach (var key in new[] { (int)'1', '9', 'L', 'V', 'Q', 0x22 }) Key(key);
        await Task.Delay(500);
        var eventThread = (Thread)typeof(MpvPlayer).GetField("_eventThread", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(player)!;
        Require(eventThread.IsAlive, "Q sent through the video window shut down the mpv event pump.");
        Require(player.GetPropertyDouble("contrast") == contrast && player.GetPropertyDouble("volume") == volume &&
            player.GetPropertyFlag("sub-visibility") == subtitleVisibility, "A built-in key changed playback state.");
        Program.Log("PASS: Q, number keys, loop, subtitle visibility and Page Down leave the embedded player in control while no live channel is on.");
        foreach (var (vk, intent) in new[] { (0x20, "silo-pause-toggle"), ((int)'K', "silo-pause-toggle"),
                     ((int)'N', "silo-minimize"), ((int)'J', "silo-subtitle-cycle"),
                     ((int)'F', "silo-fullscreen-toggle"), ((int)'P', "silo-pip-toggle"), (0x1b, "silo-escape-unhandled") })
        {
            var previous = intents.Count(message => message == intent);
            Key(vk);
            await Until(() => intents.Count(message => message == intent) > previous);
        }
        Program.Log("PASS: native popup transport, minimize, subtitle-cycle, fullscreen, PiP and Escape keys dispatch OSC actions.");

        var service = SiloPlayer.App.Services.GetRequiredService<PlayerService>();
        const BindingFlags instance = BindingFlags.Instance | BindingFlags.NonPublic;
        var servicePlayer = typeof(PlayerService).GetField("_mpv", instance)!;
        servicePlayer.SetValue(service, player);
        typeof(PlayerService).GetField("_videoWindow", instance)!.SetValue(service, video);
        typeof(PlayerService).GetMethod("WireMpvEvents", instance)!.Invoke(service, null);
        Command(player, "quit");
        await Until(() => servicePlayer.GetValue(service) == null);
        Program.Log("PASS: explicit native shutdown retires the service's dead player.");
    }

    [DllImport("user32.dll")]
    private static extern IntPtr SendMessageW(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool IsWindow(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern IntPtr GetWindow(IntPtr hwnd, uint command);

    internal static async Task VerifyDeferredTeardownAsync(Window owner)
    {
        await using var host = new VideoHost();
        var (video, player) = (host.Video, host.Player);
        video.Create(WinRT.Interop.WindowNative.GetWindowHandle(owner));
        player.InitializeWithWindow(video.Hwnd);
        video.SetMpv(player);
        var hwnd = video.Hwnd;
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        player.PlaybackRestarted += () =>
        {
            ready.TrySetResult();
            release.Wait(TimeSpan.FromSeconds(10));
        };
        var clip = Path.Combine(Program.ResultDirectory, "deferred-teardown.y4m");
        GenerateClip(clip, 48, 300);
        Command(player, "loadfile", clip);
        await ready.Task.WaitAsync(TimeSpan.FromSeconds(8));
        var service = SiloPlayer.App.Services.GetRequiredService<PlayerService>();
        const BindingFlags instance = BindingFlags.Instance | BindingFlags.NonPublic;
        typeof(PlayerService).GetField("_mpv", instance)!.SetValue(service, player);
        typeof(PlayerService).GetField("_videoWindow", instance)!.SetValue(service, video);
        try
        {
            var elapsed = Stopwatch.StartNew();
            typeof(PlayerService).GetMethod("ResetFailedMpvInitialization", instance)!.Invoke(service, null);
            Require(elapsed.Elapsed < TimeSpan.FromMilliseconds(500), $"Retiring mpv blocked the dispatcher for {elapsed.ElapsedMilliseconds} ms.");
            Require(IsWindow(hwnd) && !player.NativeCleanupCompletion.IsCompleted,
                "The video HWND was destroyed while its native event thread was still active.");
            Program.Log($"PASS: mpv reset returned in {elapsed.ElapsedMilliseconds} ms with the old HWND intact during native cleanup.");
        }
        finally { release.Set(); }
        await Until(() => !IsWindow(hwnd));
        Require(player.NativeCleanupCompletion.IsCompletedSuccessfully, "The video HWND was destroyed before native cleanup completed.");
        Program.Log("PASS: retired video HWND is destroyed on the dispatcher after native cleanup.");
        await VerifyTerminalCloseAsync(owner, clip);
        await VerifyConcurrentRetirementAsync(owner);
    }

    private static async Task VerifyTerminalCloseAsync(Window owner, string clip)
    {
        using var http = new HttpClient(new FixtureWire());
        var api = new SiloApiClient(http); api.SetBaseUrl("https://hud-review.fixture.invalid");
        using var auth = new AuthService(api, new AuthApi(api));
        await using var host = new VideoHost();
        using var service = new PlayerService(new PlaybackApi(api), new CatalogApi(api), auth, api,
            new SettingsService(Path.Combine(Program.ResultDirectory, "terminal-settings")), new SettingsApi(api));
        host.Video.Create(WinRT.Interop.WindowNative.GetWindowHandle(owner));
        host.Player.InitializeWithWindow(host.Video.Hwnd);
        host.Video.SetMpv(host.Player);
        Set(service, "_mpv", host.Player);
        Set(service, "_videoWindow", host.Video);
        service.SetState(PlayerState.Expanded);

        var blocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        host.Player.PlaybackRestarted += () =>
        {
            blocked.TrySetResult();
            release.Wait(TimeSpan.FromSeconds(10));
        };
        var detachedAtReset = false;
        service.SubtitlePreferencesChanged += () => detachedAtReset = service.Mpv == null;
        try
        {
            Command(host.Player, "loadfile", clip);
            await blocked.Task.WaitAsync(TimeSpan.FromSeconds(8));
            var elapsed = Stopwatch.StartNew();
            typeof(PlayerService).GetMethod("BeginNativeShutdown", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(service, null);
            var close = service.CloseAsync();
            Require(elapsed.Elapsed < TimeSpan.FromSeconds(1), $"Terminal close blocked the dispatcher for {elapsed.ElapsedMilliseconds} ms.");
            await close.WaitAsync(TimeSpan.FromSeconds(3));
            Require(detachedAtReset && !host.Player.NativeCleanupCompletion.IsCompleted && IsWindow(host.Video.Hwnd),
                "Terminal close must detach before subtitle reset and keep the HWND alive during blocked cleanup.");
        }
        finally { release.Set(); }
        await Until(() => !IsWindow(host.Video.Hwnd));
        Program.Log("PASS: terminal close detaches before subtitle reset without waiting for the blocked playback worker.");
    }

    private static async Task VerifyConcurrentRetirementAsync(Window owner)
    {
        using var http = new HttpClient(new FixtureWire());
        var api = new SiloApiClient(http); api.SetBaseUrl("https://hud-review.fixture.invalid");
        using var auth = new AuthService(api, new AuthApi(api));
        var service = new PlayerService(new PlaybackApi(api), new CatalogApi(api), auth, api,
            new SettingsService(Path.Combine(Program.ResultDirectory, "retirement-settings")), new SettingsApi(api));
        await using var host = new VideoHost();
        var parent = WinRT.Interop.WindowNative.GetWindowHandle(owner);
        host.Video.Create(parent);
        var hwnd = host.Video.Hwnd;
        host.Player.InitializeWithWindow(hwnd);
        host.Video.SetMpv(host.Player);
        Set(service, "_mpv", host.Player);
        Set(service, "_videoWindow", host.Video);
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var reset = typeof(PlayerService).GetMethod("ResetFailedMpvInitialization", flags)!;
        var shutdown = typeof(PlayerService).GetMethod("ShutdownNativePlaybackAsync", flags)!;
        Task Close(TimeSpan timeout) => (Task)shutdown.Invoke(service, [timeout])!;
        Task closing;
        using (var lease = (IDisposable)typeof(MpvPlayer).GetMethod("EnterNative", flags)!.Invoke(host.Player, null)!)
        {
            var dispose = Task.Run(service.Dispose);
            reset.Invoke(service, null);
            await dispose.WaitAsync(TimeSpan.FromSeconds(3));
            await Task.Yield();
            Require(IsWindow(hwnd) && !host.Player.NativeCleanupCompletion.IsCompleted,
                "Concurrent reset/dispose destroyed the leased renderer's window.");
            closing = Close(TimeSpan.FromSeconds(5));
            Require(!closing.IsCompleted && GetWindow(hwnd, 4 /* GW_OWNER */) == parent,
                "Terminal close skipped the outstanding retirement.");
            await Close(TimeSpan.Zero);
            Require(IsWindow(hwnd) && GetWindow(hwnd, 4) == IntPtr.Zero,
                "A shutdown timeout must detach, not destroy, a leased HWND.");
        }
        await closing.WaitAsync(TimeSpan.FromSeconds(6));
        Require(host.Player.NativeCleanupCompletion.IsCompletedSuccessfully && !IsWindow(hwnd),
            "Terminal close did not finish the retired window on the dispatcher.");
        Program.Log("PASS: reset/dispose and terminal close preserve a leased HWND through bounded shutdown.");
    }

    internal static async Task VerifyPipelineSnapshotsAsync(Window owner)
    {
        await using var host = new VideoHost();
        var (video, player) = (host.Video, host.Player);
        video.Create(WinRT.Interop.WindowNative.GetWindowHandle(owner));
        player.InitializeWithWindow(video.Hwnd);
        var clip = Path.Combine(Program.ResultDirectory, "pipeline.y4m");
        GenerateClip(clip, 48, 300);
        var restarts = 0;
        player.PlaybackRestarted += () => Interlocked.Increment(ref restarts);
        player.Pause();
        player.LoadFile(clip);
        await Until(() => Volatile.Read(ref restarts) >= 1);
        for (var i = 1; i <= 6; i++)
        {
            var before = Volatile.Read(ref restarts);
            player.Seek(i);
            await Until(() => Volatile.Read(ref restarts) > before);
        }
        var replacement = Volatile.Read(ref restarts);
        player.LoadFile(clip);
        await Until(() => Volatile.Read(ref restarts) > replacement);

        var path = Path.Combine(Program.ResultDirectory, "diagnostics", "playback-current.jsonl");
        int snapshots = 0, loggedRestarts = 0;
        await Until(() =>
        {
            if (!File.Exists(path)) return false;
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new StreamReader(stream);
            snapshots = loggedRestarts = 0;
            while (reader.ReadLine() is { } line)
            {
                if (line.Contains("\"Event\":\"video_pipeline\"", StringComparison.Ordinal)) snapshots++;
                if (line.Contains("\"Event\":\"playback_restart\"", StringComparison.Ordinal)) loggedRestarts++;
            }
            return loggedRestarts >= replacement + 1;
        });
        Require(snapshots == 2, $"Expected one pipeline snapshot per load, measured {snapshots} across {loggedRestarts} restarts.");
        Program.Log($"PASS: {snapshots} video-pipeline snapshots across two loads and {loggedRestarts} playback restarts.");
    }


    internal static async Task VerifyOscTickLifecycleAsync(Window owner)
    {
        await using var host = new VideoHost();
        var (video, player) = (host.Video, host.Player);
        owner.AppWindow.MoveAndResize(new RectInt32(-20000, -20000, 960, 540));
        video.Create(WinRT.Interop.WindowNative.GetWindowHandle(owner));
        video.Show();
        player.InitializeWithWindow(video.Hwnd);
        video.SetMpv(player);
        var script = Path.Combine(Program.AppDirectory, "libs", "mpv", "scripts", "silo-osc.lua");
        var observer = Path.Combine(Program.ResultDirectory, "osc-tick-observer.lua");
        var reports = new ConcurrentDictionary<string, TaskCompletionSource<string[]>>();
        var cursorVisibility = 0;
        player.ScriptMessageReceived += message =>
        {
            if (message.Length == 6 && message[0] == "silo-osc-ticks" && reports.TryRemove(message[1], out var report))
                report.TrySetResult(message);
            else if (message is ["silo-cursor-visible"]) Volatile.Write(ref cursorVisibility, 1);
            else if (message is ["silo-cursor-hidden"]) Volatile.Write(ref cursorVisibility, -1);
        };
        await File.WriteAllTextAsync(observer, await File.ReadAllTextAsync(script) + """

            local ticks = 0
            local original = render_osc
            render_osc = function(...) ticks = ticks + 1; return original(...) end
            mp.register_script_message('osc-tick-fixture-query', function(request)
                mp.commandv('script-message', 'silo-osc-ticks', request, tostring(ticks),
                    tostring(state.tick_timer:is_enabled()), tostring(state.current_alpha),
                    tostring(#(state.playback_failure_actions or {}) == 2))
            end)
            """);
        Command(player, "load-script", observer);
        async Task<(int Count, bool Enabled, double Alpha, bool FailureCard)> Read()
        {
            var id = Guid.NewGuid().ToString("N");
            var reply = reports[id] = new(TaskCreationOptions.RunContinuationsAsynchronously);
            player.SendScriptMessage("osc-tick-fixture-query", id);
            var message = await reply.Task.WaitAsync(TimeSpan.FromSeconds(5));
            return (int.Parse(message[2]), bool.Parse(message[3]),
                double.Parse(message[4], System.Globalization.CultureInfo.InvariantCulture), bool.Parse(message[5]));
        }
        async Task<int> CountAsync(bool enabled)
        {
            await Task.Delay(150);
            var start = await Read();
            await Task.Delay(1000);
            var end = await Read();
            Require(end.Enabled == enabled, "Unexpected Lua redraw timer state.");
            return end.Count - start.Count;
        }
        var initial = await CountAsync(false);
        var clip = Path.Combine(Program.ResultDirectory, "osc-lifecycle.y4m");
        GenerateClip(clip, 48, 900);
        async Task LoadClip()
        {
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void Restarted() => ready.TrySetResult();
            player.PlaybackRestarted += Restarted;
            try
            {
                player.LoadFile(clip);
                await ready.Task.WaitAsync(TimeSpan.FromSeconds(10));
            }
            finally { player.PlaybackRestarted -= Restarted; }
        }
        await LoadClip();
        var visible = await CountAsync(true);
        player.SendScriptMessage("osc-set-visibility", "false");
        var disabled = await CountAsync(false);
        player.SendScriptMessage("osc-set-visibility", "true");
        player.SendScriptMessage("osc-hide");
        await Task.Delay(450);
        Require((await Read()).Alpha < .1, "OSC did not fade normally after it resumed.");
        player.SendScriptMessage("osc-mouse-move", "450", "290", "true");
        await Task.Delay(450);
        Require((await Read()).Alpha > .95, "First pointer move did not fade the resumed OSC in.");
        player.Pause();
        player.Stop();
        var idle = await CountAsync(false);
        Require(initial == 0 && disabled == 0 && idle == 0 && visible >= 20,
            $"Unexpected redraws per second: prewarm={initial}, visible={visible}, disabled={disabled}, stopped={idle}.");
        Require((await Read()).Alpha == 0, "The transport HUD was left visible after stopping playback.");

        player.Play();
        await LoadClip();
        player.SendScriptMessage("osc-hide");
        await Task.Delay(450);
        Require((await Read()).Alpha < .1 && Volatile.Read(ref cursorVisibility) == -1,
            "The HUD and cursor must be hidden before the load failure.");
        var loadFailed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        player.PlaybackError += _ => loadFailed.TrySetResult();
        player.LoadFile(Path.Combine(Program.ResultDirectory, $"missing-{Guid.NewGuid():N}.y4m"));
        await loadFailed.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await Until(() => player.GetPropertyFlag("idle-active"));
        player.SendScriptMessage("osc-show-playback-failure", """{"can_retry":true}""");
        player.SendScriptMessage("osc-mouse-move", "450", "290", "true");
        var failed = await CountAsync(false);
        Require((await Read()).FailureCard && Volatile.Read(ref cursorVisibility) == 1,
            "The Retry/Exit card did not have a visible cursor after a pointer move.");
        Require(failed == 0, "The failure card should not cause periodic HUD redraws while idle.");
        Program.Log($"PASS: OSC redraws/s prewarm={initial}, visible={visible}, disabled={disabled}, stopped={idle}, failed={failed}; fade and failure-card cursor preserved.");
    }

    internal static async Task RunAsync(Window owner, string? reviewCase = null, bool introOnly = false)
    {
        if (reviewCase is not (null or "all" or "fit" or "exit" or "minimize"))
            throw new ArgumentException("Unknown HUD review case.", nameof(reviewCase));
        var productionActions = reviewCase != null;
        var runPrefix = productionActions ? "service-" : "";
        using var foreground = new HudForegroundProbe(runPrefix);
        if (owner.AppWindow.Presenter is OverlappedPresenter presenter) presenter.SetBorderAndTitleBar(false, false);
        owner.AppWindow.MoveAndResize(new RectInt32(-20000, -20000, 1280, 720));
        await using var host = new VideoHost();
        var (video, player) = (host.Video, host.Player);
        video.Create(WinRT.Interop.WindowNative.GetWindowHandle(owner)); video.Show();
        player.InitializeWithWindow(video.Hwnd); video.SetMpv(player);
        player.SetProperty("ao", "null"); player.SetProperty("loop-file", "inf");
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = new ConcurrentDictionary<string, TaskCompletionSource<Probe>>();
        var intents = new ConcurrentQueue<string>();
        player.ScriptMessageReceived += message =>
        {
            if (message.Length == 0) return;
            if (message[0] == "silo-hud-fixture-ready") ready.TrySetResult();
            else if (message[0] == "silo-hud-fixture" && message.Length > 2 && pending.TryRemove(message[1], out var receiver))
            {
                try { receiver.TrySetResult(JsonSerializer.Deserialize<Probe>(message[2], new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!); }
                catch (Exception error) { receiver.TrySetException(error); }
            }
            else if (message[0] is "silo-exit" or "silo-minimize" or "silo-pause-toggle" or "silo-seek-absolute") intents.Enqueue(message[0]);
        };
        var script = Path.Combine(Program.AppDirectory, "libs", "mpv", "scripts", "silo-osc.lua");
        var diagnostic = Path.Combine(Program.ResultDirectory, runPrefix + "hud-render-observer.lua");
        await File.WriteAllTextAsync(diagnostic, await File.ReadAllTextAsync(script) + """

            -- Fixture-only observation in the same Lua scope as the real OSC.
            mp.register_script_message('osc-hud-fixture-query', function(request, name)
                compute_layout()
                local r = name == 'intro' and (state.skip_rect or {}) or state.layout[name] or {}
                mp.commandv('script-message', 'silo-hud-fixture', request, require('mp.utils').format_json({
                    x=r.x or 0,y=r.y or 0,w=r.w or 0,h=r.h or 0,alpha=state.current_alpha,
                    pressed=state.pressed_control or '',focus=state.controller_focus_name or '',target=state.target_alpha,
                    skip=state.skip_visible,timed=state.skip_timed == true,progress=state.skip_progress or 0,
                    label=state.skip_visible and state.skip_label or '',nextAvailable=state.next_ep_available,
                    undoCaption=state.skip_overlay ~= nil and state.skip_overlay.data:find('Intro skipped', 1, true) ~= nil,
                    outputWidth=state.osd_width,outputHeight=state.osd_height}))
            end)
            mp.commandv('script-message', 'silo-hud-fixture-ready')
            """);
        Command(player, "load-script", diagnostic);
        await ready.Task.WaitAsync(TimeSpan.FromSeconds(8));
        if (introOnly)
        {
            var clip = Path.Combine(Program.ResultDirectory, "intro.y4m");
            GenerateClip(clip, 48, 900);
            foreach (var width in new[] { 1440, 640 })
            {
                owner.AppWindow.ResizeClient(new SizeInt32(width, width * 9 / 16));
                video.SynchronizePosition();
                await LoadClip(clip);
                player.SendScriptMessage("osc-set-intro-mode", "ask");
                player.SendScriptMessage("osc-set-markers", """{"content_id":"intro-fixture","intro_start":0,"intro_end":30,"reset_auto_skip":true}""");
                var initial = await WaitForSkip(p => p is { Skip: true, Timed: true, Label: "Skip Intro" } && p.OutputWidth == width);
                player.Play();
                await WaitForSkip(p => p.Timed && p.Progress >= .8);
                player.SendScriptMessage("osc-hide");
                var expired = await WaitForSkip(p => !p.Skip && p.Alpha < .1);
                player.SendScriptMessage("osc-show");
                var offered = await WaitForSkip(p => p is { Skip: true, Timed: false, Label: "Skip Intro" } && p.Alpha >= .99);
                Require(SameBounds(initial, offered), "The intro pill moved or resized when it became untimed.");
                Require(offered.Focus == expired.Focus && offered.Y + offered.H < (await Query("seek_bar")).Y,
                    "The untimed intro stole focus or overlapped the seek bar.");
                await Capture($"{width}-intro-untimed-offer.png");
                var pauses = intents.Count(value => value == "silo-pause-toggle");
                Command(player, "keypress", "SPACE");
                await Until(() => intents.Count(value => value == "silo-pause-toggle") == pauses + 1);
                player.SendScriptMessage("osc-hide");
                await WaitForSkip(p => !p.Skip && p.Alpha < .1);
                player.SendScriptMessage("osc-show");
                await WaitForSkip(p => p.Skip && !p.Timed);

                player.SendScriptMessage("osc-set-markers", """{"content_id":"recap-fixture","recap_start":0,"recap_end":30}""");
                var recap = await WaitForSkip(p => p is { Skip: true, Timed: true, Label: "Skip Recap" });
                var filled = await WaitForSkip(p => p is { Skip: true, Timed: true, Label: "Skip Recap" } && p.Progress >= .25);
                Require(SameBounds(recap, filled), "The recap fill moved or resized the pill.");
                await Capture($"{width}-recap-timed.png");

                player.SendScriptMessage("osc-set-next-episode", "true");
                player.SendScriptMessage("osc-set-markers", """{"content_id":"credits-fixture","credits_start":5,"credits_end":26}""");
                await WaitForSkip(p => p is { Skip: true, Timed: true, Label: "Skip Credits", NextAvailable: true } && p.Progress >= .12);
                await Capture($"{width}-credits-next-episode-timed.png");
                var seeks = intents.Count(value => value == "silo-seek-absolute");
                SendMessageW(video.Hwnd, 0x0100 /* WM_KEYDOWN */, new IntPtr(0x0D /* VK_RETURN */), IntPtr.Zero);
                await Until(() => intents.Count(value => value == "silo-seek-absolute") == seeks + 1);
                player.Seek(26);
                await WaitForSkip(p => player.Position >= 26 && !p.Skip);
                player.Seek(15);
                await WaitForSkip(p => Math.Abs(player.Position - 15) < .3 && !p.Skip);
                Program.Log($"PASS: {width}px timed recap fill, timed credits with a next episode, and untimed intro with controls shown and stable bounds.");

                await LoadClip(clip);
                player.SendScriptMessage("osc-set-next-episode", "false");
                player.SendScriptMessage("osc-set-markers", """{"content_id":"preview-fixture","preview_start":0,"preview_end":30}""");
                var preview = await WaitForSkip(p => p is { Timed: true, Label: "Skip Preview", UndoCaption: false } && p.OutputWidth == width);
                player.Play();
                var filledPreview = await WaitForSkip(p => p is { Timed: true, Label: "Skip Preview" } && p.Progress >= .25);
                Require(SameBounds(preview, filledPreview), "The preview fill moved or resized the pill.");
                await Capture($"{width}-preview-timed.png");

                await LoadClip(clip);
                var seekBarBeforeUndo = await Query("seek_bar");
                seeks = intents.Count(value => value == "silo-seek-absolute");
                player.SendScriptMessage("osc-set-intro-mode", "always");
                player.SendScriptMessage("osc-set-markers", """{"content_id":"undo-fixture","intro_start":0,"intro_end":20}""");
                await Until(() => intents.Count(value => value == "silo-seek-absolute") == seeks + 1);
                player.Seek(20);
                var undo = await WaitForSkip(p => p is { Timed: true, Label: "Watch Intro", UndoCaption: true });
                player.Play();
                var filledUndo = await WaitForSkip(p => p is { Timed: true, Label: "Watch Intro", UndoCaption: true } && p.Progress >= .25);
                Require(SameBounds(undo, filledUndo) && undo.X + undo.W == preview.X + preview.W && undo.Y == preview.Y
                    && SameBounds(seekBarBeforeUndo, await Query("seek_bar")), "The undo caption moved the action or transport bounds.");
                await Capture($"{width}-watch-intro-caption.png");
                Program.Log($"PASS: {width}px timed Skip Preview and Watch Intro with a separate Intro skipped caption and stable bounds.");
            }
            return;

            async Task<Probe> WaitForSkip(Func<Probe, bool> predicate)
            {
                var deadline = Stopwatch.StartNew();
                Probe current;
                do
                {
                    current = await Query("intro");
                    if (predicate(current)) return current;
                    await Task.Delay(30);
                } while (deadline.Elapsed < TimeSpan.FromSeconds(13));
                throw new InvalidOperationException($"The skip pill did not reach the expected state. Last probe {current}.");
            }

            static bool SameBounds(Probe a, Probe b) => a.X == b.X && a.Y == b.Y && a.W == b.W && a.H == b.H;
        }
        var observations = new List<object>();
        foreach (var size in new[] { (960, 540), (1920, 1080) })
        foreach (var shade in new[] { (byte)16, (byte)235 })
        {
            if (reviewCase == "fit" && size.Item1 < 1920) continue;
            owner.AppWindow.MoveAndResize(new RectInt32(-20000, -20000, size.Item1, size.Item2));
            video.SynchronizePosition();
            var clip = Path.Combine(Program.ResultDirectory, $"synthetic-{shade}.y4m");
            if (!File.Exists(clip)) GenerateClip(clip, shade);
            await LoadClip(clip);
            player.SendScriptMessage("osc-set-title", "Synthetic OSC verification", "Local fixture only");
            player.SendScriptMessage("osc-mouse-move", "400", "200");
            player.SendScriptMessage("osc-show");
            var geometry = await Query("btn_exit");
            for (var i = 0; geometry.Alpha < .99 && i < 40; i++) { await Task.Delay(25); geometry = await Query("btn_exit"); }
            Require(geometry.Alpha >= .99 && geometry.W > 0, "OSC did not become fully visible");
            if (reviewCase == null && size.Item1 == 960 && shade == 16)
            {
                player.SendScriptMessage("osc-controller-nav", "right");
                Require((await Query("btn_play")).Focus != "", "Controller must own focus before content replacement.");
                // Do not use osc-set-visibility to clean up on behalf of file-loaded.
                await LoadClip(clip, resetVisibility: false);
                Require((await Query("btn_play")).Focus == "", "File load retained the outgoing controller focus.");
                player.Play(); await Until(() => !player.IsPaused);
                await Task.Delay(3600);
                var hidden = await Query("btn_play");
                Require(hidden.Target == 0 && hidden.Alpha < .1,
                    "Replaced content could not auto-hide without pointer input.");
                observations.Add(new { fileLoadRetiresFocusAndHides = true });
                player.Pause(); await Until(() => player.IsPaused);
                player.SendScriptMessage("osc-show"); await Task.Delay(350);
            }
            if (size.Item1 >= 1920 && reviewCase is "all" or "fit")
            {
                // #3993 groups Fit with Picture in picture and Playback info in More.
                var more = await Query("btn_more");
                Require(more.W > 0, "Fit fixture needs the desktop More button.");
                player.SetProperty("panscan", "0");
                player.Play(); await Until(() => !player.IsPaused);
                async Task ClickFitThroughMore()
                {
                    var mx = (more.X + more.W / 2).ToString(System.Globalization.CultureInfo.InvariantCulture);
                    var my = (more.Y + more.H / 2).ToString(System.Globalization.CultureInfo.InvariantCulture);
                    player.SendScriptMessage("osc-mouse-move", mx, my);
                    player.SendScriptMessage("osc-mouse-down", mx, my);
                    player.SendScriptMessage("osc-mouse-up", mx, my);
                    await Task.Delay(150);
                    var fit = await Query("overflow_btn_fill");
                    Require(fit.W > 0, "More did not offer Fit.");
                    var fx = (fit.X + fit.W / 2).ToString(System.Globalization.CultureInfo.InvariantCulture);
                    var fy = (fit.Y + fit.H / 2).ToString(System.Globalization.CultureInfo.InvariantCulture);
                    player.SendScriptMessage("osc-mouse-move", fx, fy);
                    player.SendScriptMessage("osc-mouse-down", fx, fy);
                    player.SendScriptMessage("osc-mouse-up", fx, fy);
                }
                await ClickFitThroughMore();
                await Task.Delay(100);
                Require(player.GetPropertyDouble("panscan") > 0, "Fit from More did not change the video fit.");
                player.SendScriptMessage("osc-mouse-move", "400", "200");
                await Task.Delay(3600);
                var hidden = await Query("btn_more");
                await Capture($"{size.Item1}-{shade}-fit-autohide.png");
                Program.Log($"Fit native normal timer: focus={hidden.Focus}, target={hidden.Target}, alpha={hidden.Alpha}.");
                Require(hidden.Focus == "" && hidden.Target == 0 && hidden.Alpha < .1,
                    "Native Fit pointer gesture stranded controller focus and prevented actual auto-hide.");
                player.SendScriptMessage("osc-show"); await Task.Delay(250);
                await ClickFitThroughMore();
                player.SendScriptMessage("osc-mouse-leave"); await Task.Delay(850);
                hidden = await Query("btn_more");
                Require(hidden.Focus == "" && hidden.Target == 0 && hidden.Alpha < .1,
                    "Native Fit pointer leave stranded the HUD.");
                observations.Add(new { size.Item1, shade, fitNormalAndLeaveHide = true });
                if (reviewCase == "fit") continue;
            }
            foreach (var button in new[] { "btn_exit", "btn_minimize" })
            {
                if (productionActions && reviewCase != "all" && reviewCase != button[4..]) continue;
                if (productionActions) await LoadClip(clip);
                var prefix = $"{runPrefix}{size.Item1}-{shade}-{button}";
                await using var service = productionActions ? new HudServiceDispatch(owner, video, player, prefix) : null;
                while (intents.TryDequeue(out _)) { }
                var r = await Query(button);
                player.SendScriptMessage("osc-mouse-move", "400", "200");
                await Task.Delay(80);
                var normal = await Capture(prefix + "-normal.png");
                var x = (r.X + r.W / 2).ToString(System.Globalization.CultureInfo.InvariantCulture);
                var y = (r.Y + r.H / 2).ToString(System.Globalization.CultureInfo.InvariantCulture);
                player.SendScriptMessage("osc-mouse-move", x, y);
                await Task.Delay(80);
                var hover = await Capture(prefix + "-hover.png");
                player.SendScriptMessage("osc-mouse-down", x, y);
                var held = await Query(button);
                await Task.Delay(80);
                if (service != null)
                {
                    Program.Log($"Held {button}: service={service.State}, visible={IsWindowVisible(video.Hwnd)}, intents={intents.Count}.");
                    Require(service.State == PlayerState.Expanded && IsWindowVisible(video.Hwnd) && intents.IsEmpty,
                        "Top chrome dispatched its real service action before the held press could render.");
                }
                var pressed = await Capture(prefix + "-pressed.png");
                player.SendScriptMessage("osc-mouse-up", x, y);
                player.SendScriptMessage("osc-video-click", x, y);
                await Task.Delay(80);
                if (service != null)
                {
                    await service.Completion.WaitAsync(TimeSpan.FromSeconds(8));
                    await Until(() => service.State == (button == "btn_exit" ? PlayerState.Idle : PlayerState.Minimized));
                    Require(intents.ToArray().SequenceEqual(new[] { button == "btn_exit" ? "silo-exit" : "silo-minimize" }),
                        "Real service gesture emitted an extra intent.");
                    var hoverDelta = DifferentPixels(normal, hover, r);
                    var pressDelta = DifferentPixels(hover, pressed, r);
                    Require(hoverDelta > 30 && pressDelta > 30 && held.Pressed == button,
                        "Real service gesture omitted visible held feedback.");
                    observations.Add(new { size.Item1, size.Item2, shade, button, hoverDelta, pressDelta, serviceState = service.State.ToString() });
                    continue;
                }
                var release = await Capture(prefix + "-release.png");
                var hoverPixels = DifferentPixels(normal, hover, r);
                var pressPixels = DifferentPixels(hover, pressed, r);
                Require(hoverPixels > 30 && pressPixels > 30, $"{button} lacks actual hover/press pixels: {hoverPixels}/{pressPixels}");
                Require(DifferentPixels(hover, release, r) < 8, "Released chrome did not return to its hover appearance");
                Require(held.Pressed == button, "Actual Lua did not retain held-control feedback");
                var released = await Query(button);
                Require(released.Pressed == "" && player.IsPaused, "Chrome release changed paused intent or retained feedback");
                Require(intents.ToArray().SequenceEqual(new[] { button == "btn_exit" ? "silo-exit" : "silo-minimize" }), "Chrome gesture dispatched an extra playback intent");
                observations.Add(new { size.Item1, size.Item2, shade, button, hoverPixels, pressPixels, paused = player.IsPaused });
            }
            if (productionActions) await LoadClip(clip);
            player.Play(); await Until(() => !player.IsPaused);
            var start = player.Position; await Task.Delay(350);
            Require(player.Position > start + .1, "Playback failed to continue after chrome interaction");
        }
        await File.WriteAllTextAsync(Path.Combine(Program.ResultDirectory, runPrefix + "hud-observations.json"), JsonSerializer.Serialize(new
        {
            script, scriptSha256 = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(script))), observations,
            scope = "Actual offscreen libmpv window/ASS screenshots; scripted native-host message sequence, synthetic data. No physical input/display parity or installed-app control."
        }, new JsonSerializerOptions { WriteIndented = true }));
        Program.Log(productionActions
            ? $"PASS: actual HUD review case {reviewCase}; real service dispatch and/or Fit timer outcomes recorded."
            : "PASS: actual OSC top chrome hover/press/release pixels on bright/dark960/1920 video; one intent, paused continuity and resumed playback.");
        await Task.Delay(50);

        async Task LoadClip(string clip, bool resetVisibility = true)
        {
            var loaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void Loaded() => loaded.TrySetResult();
            player.FileLoaded += Loaded;
            try { player.LoadFile(clip); await loaded.Task.WaitAsync(TimeSpan.FromSeconds(8)); }
            finally { player.FileLoaded -= Loaded; }
            player.Pause(); await Until(() => player.IsPaused && player.GetPropertyFlag("vo-configured"));
            if (resetVisibility) player.SendScriptMessage("osc-set-visibility", "true");
            player.SendScriptMessage("osc-show"); await Task.Delay(250);
        }

        async Task<Probe> Query(string name)
        {
            var request = Guid.NewGuid().ToString("N");
            var receiver = new TaskCompletionSource<Probe>(TaskCreationOptions.RunContinuationsAsynchronously);
            pending[request] = receiver;
            try { player.SendScriptMessage("osc-hud-fixture-query", request, name); return await receiver.Task.WaitAsync(TimeSpan.FromSeconds(4)); }
            finally { pending.TryRemove(request, out _); }
        }
        async Task<Frame> Capture(string name)
        {
            var path = Path.Combine(Program.ResultDirectory, name);
            Command(player, "screenshot-to-file", path, "window");
            var file = await StorageFile.GetFileFromPathAsync(path);
            using var stream = await file.OpenReadAsync();
            var decoder = await BitmapDecoder.CreateAsync(stream);
            var pixels = await decoder.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore,
                new BitmapTransform(), ExifOrientationMode.IgnoreExifOrientation, ColorManagementMode.DoNotColorManage);
            return new Frame((int)decoder.PixelWidth, (int)decoder.PixelHeight, pixels.DetachPixelData());
        }
    }

    private sealed record Frame(int Width, int Height, byte[] Pixels);
    private sealed record Probe(double X, double Y, double W, double H, double Alpha, string Pressed, int OutputWidth, int OutputHeight, string Focus, double Target, bool Skip, bool Timed, double Progress, string Label, bool NextAvailable, bool UndoCaption);
    private static void Set(object target, string name, object? value) => target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(target, value);
    private sealed class FixtureWire : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Require(request.RequestUri?.Host == "hud-review.fixture.invalid", "HUD fixture attempted external networking.");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("{}") });
        }
    }
    private sealed class HudServiceDispatch : IAsyncDisposable
    {
        private readonly Window _owner;
        private readonly MpvPlayer _player;
        private readonly HttpClient _http = new(new FixtureWire());
        private readonly AuthService _auth;
        private readonly PlayerService _service;
        private readonly TaskCompletionSource _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _started;
        internal PlayerState State => _service.State;
        internal Task Completion => _completion.Task;

        internal HudServiceDispatch(Window owner, MpvVideoWindow video, MpvPlayer player, string prefix)
        {
            _owner = owner; _player = player;
            var api = new SiloApiClient(_http); api.SetBaseUrl("https://hud-review.fixture.invalid");
            _auth = new AuthService(api, new AuthApi(api));
            _service = new PlayerService(new PlaybackApi(api), new CatalogApi(api), _auth, api,
                new SettingsService(Path.Combine(Program.ResultDirectory, prefix + "-settings")), new SettingsApi(api));
            Set(_service, "_mpv", player); Set(_service, "_videoWindow", video);
            _service.SetState(PlayerState.Expanded);
            _player.ScriptMessageReceived += Dispatch;
        }

        private void Dispatch(string[] args)
        {
            if (args.Length == 0 || args[0] is not ("silo-exit" or "silo-minimize")) return;
            if (Interlocked.Exchange(ref _started, 1) != 0) return; // Original observer still counts duplicates.
            // Use the real service methods and dispatcher delivery from
            // OnScriptMessage without starting the account shell.
            if (!_owner.DispatcherQueue.TryEnqueue(async () =>
            {
                try
                {
                    if (args[0] == "silo-exit") await _service.CloseAsync();
                    else _service.Minimize();
                    _completion.TrySetResult();
                }
                catch (Exception ex) { _completion.TrySetException(ex); }
            })) _completion.TrySetException(new InvalidOperationException("Fixture dispatcher retired."));
        }

        public async ValueTask DisposeAsync()
        {
            _player.ScriptMessageReceived -= Dispatch;
            try { if (Volatile.Read(ref _started) != 0) await Completion.WaitAsync(TimeSpan.FromSeconds(8)); }
            finally
            {
                Set(_service, "_mpv", null); Set(_service, "_videoWindow", null);
                _service.Dispose(); _auth.Dispose(); _http.Dispose();
            }
        }
    }
    private sealed class HudForegroundProbe : IDisposable
    {
        private readonly ConcurrentQueue<long> _events = new();
        private readonly WinEventCallback _callback;
        private readonly IntPtr _hook;
        private readonly string _prefix;
        internal HudForegroundProbe(string prefix)
        {
            _prefix = prefix;
            _callback = (_, _, hwnd, _, _, _, _) => _events.Enqueue(hwnd.ToInt64());
            _hook = SetWinEventHook(3, 3, IntPtr.Zero, _callback, (uint)Environment.ProcessId, 0, 0);
            Require(_hook != IntPtr.Zero, "Cannot observe fixture foreground events.");
        }
        internal void Complete()
        {
            GetWindowThreadProcessId(GetForegroundWindow(), out var foregroundProcess);
            File.WriteAllText(Path.Combine(Program.ResultDirectory, _prefix + "hud-foreground.json"),
                JsonSerializer.Serialize(new { fixtureProcess = Environment.ProcessId, ownedForegroundEvents = _events.ToArray(), foregroundProcess }));
            Require(_events.IsEmpty && foregroundProcess != Environment.ProcessId, "HUD fixture acquired foreground.");
        }
        public void Dispose()
        {
            try { Complete(); }
            finally { UnhookWinEvent(_hook); GC.KeepAlive(_callback); }
        }
    }
    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate void WinEventCallback(IntPtr hook, uint evt, IntPtr hwnd, int obj, int child, uint thread, uint time);
    [DllImport("user32.dll")] private static extern IntPtr SetWinEventHook(uint min, uint max, IntPtr module, WinEventCallback callback, uint process, uint thread, uint flags);
    [DllImport("user32.dll")] private static extern bool UnhookWinEvent(IntPtr hook);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint process);
    private static int DifferentPixels(Frame a, Frame b, Probe rect)
    {
        Require(a.Width == b.Width && a.Height == b.Height, "Capture sizes changed mid-gesture");
        var xScale = a.Width / (double)rect.OutputWidth; var yScale = a.Height / (double)rect.OutputHeight;
        var count = 0;
        for (var y = Math.Max(0, (int)(rect.Y * yScale)); y < Math.Min(a.Height, (int)((rect.Y + rect.H) * yScale)); y++)
        for (var x = Math.Max(0, (int)(rect.X * xScale)); x < Math.Min(a.Width, (int)((rect.X + rect.W) * xScale)); x++)
        {
            var offset = (y * a.Width + x) * 4;
            if (Enumerable.Range(0, 3).Any(channel => Math.Abs(a.Pixels[offset + channel] - b.Pixels[offset + channel]) > 8)) count++;
        }
        return count;
    }
    private static void GenerateClip(string path, byte shade, int frames = 60)
    {
        using var stream = File.Create(path);
        stream.Write(Encoding.ASCII.GetBytes("YUV4MPEG2 W160 H90 F30:1 Ip A1:1 C420jpeg\n"));
        var pixels = new byte[160 * 90 * 3 / 2]; Array.Fill(pixels, (byte)128); Array.Fill(pixels, shade, 0, 160 * 90);
        for (var i = 0; i < frames; i++) { stream.Write(Encoding.ASCII.GetBytes("FRAME\n")); stream.Write(pixels); }
    }
    private static void Command(MpvPlayer player, params string[] args) => Require(
        typeof(MpvPlayer).GetMethod("Command", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(player, [args]) is true,
        "Native OSC fixture command failed: " + args[0]);
    private static void Require(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
    private static async Task Until(Func<bool> predicate)
    {
        var watch = Stopwatch.StartNew();
        while (!predicate()) { if (watch.Elapsed > TimeSpan.FromSeconds(8)) throw new TimeoutException("Native OSC state deadline"); await Task.Delay(25); }
    }
}
