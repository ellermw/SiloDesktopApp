using System.Collections.Concurrent;
using System.Net.Http;
using System.Reflection;
using System.Text.Json;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.DirectConnections;
using SiloPlayer.Core.Models.Playback;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.DirectConnections;
using SiloPlayer.Player;
using SiloPlayer.Services;
using Windows.Graphics;

internal static partial class OscHudStatesNativeFixture
{
    /// <summary>
    /// Direct connections in the real OSC over an offscreen libmpv window, fed by the real <see cref="PlayerService"/>: the stats
    /// overlay's "Connection" row (Direct, then the session moving to Regular, then a server without the feature), and the
    /// "Switch to Automatic" action of a <c>direct_only</c> stop, which saves Automatic. Synthetic state, no network.
    /// </summary>
    internal static async Task VerifyDirectConnectionAsync(Window owner)
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        if (owner.AppWindow.Presenter is OverlappedPresenter presenter) presenter.SetBorderAndTitleBar(false, false);
        owner.AppWindow.MoveAndResize(new RectInt32(-20000, -20000, 1280, 720));
        await using var host = new VideoHost();
        var (video, player) = (host.Video, host.Player);
        video.Create(WinRT.Interop.WindowNative.GetWindowHandle(owner)); video.Show();
        player.InitializeWithWindow(video.Hwnd); video.SetMpv(player);
        player.SetProperty("ao", "null"); player.SetProperty("loop-file", "inf");
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = new ConcurrentDictionary<string, TaskCompletionSource<JsonElement>>();
        var intents = new ConcurrentQueue<string>();
        using var http = new HttpClient(new FixtureWire());
        var api = new SiloApiClient(http); api.SetBaseUrl("https://hud-review.fixture.invalid");
        using var auth = new AuthService(api, new AuthApi(api));
        var service = new PlayerService(new PlaybackApi(api), new CatalogApi(api), auth, api,
            new SettingsService(Path.Combine(Program.ResultDirectory, "dc-osc-settings")), new SettingsApi(api));
        var onScript = typeof(PlayerService).GetMethod("OnScriptMessage", flags)!;
        player.ScriptMessageReceived += message =>
        {
            if (message.Length == 0) return;
            if (message[0] == "silo-dc-fixture-ready") ready.TrySetResult();
            else if (message[0] == "silo-dc-fixture" && message.Length > 2 && pending.TryRemove(message[1], out var receiver))
            {
                try { receiver.TrySetResult(JsonDocument.Parse(message[2]).RootElement.Clone()); }
                catch (Exception error) { receiver.TrySetException(error); }
            }
            else if (message[0] is "silo-playback-switch-automatic" or "silo-playback-retry" or "silo-exit")
            {
                intents.Enqueue(message[0]);
                // The production intent handler; it queues the action on the player's dispatcher.
                if (message[0] == "silo-playback-switch-automatic") onScript.Invoke(service, [message]);
            }
        };
        var script = Path.Combine(Program.AppDirectory, "libs", "mpv", "scripts", "silo-osc.lua");
        var observer = Path.Combine(Program.ResultDirectory, "dc-osc-observer.lua");
        await File.WriteAllTextAsync(observer, await File.ReadAllTextAsync(script) + """

            -- Fixture-only observation in the same Lua scope as the real OSC.
            mp.register_script_message('dc-fixture-query', function(request)
                local actions = {}
                for _, a in ipairs(state.playback_failure_actions or {}) do
                    table.insert(actions, { action = a.action, x = a.x, y = a.y, w = a.w, h = a.h })
                end
                local r = state.stats_panel_rect or {}
                mp.commandv('script-message', 'silo-dc-fixture', request, require('mp.utils').format_json({
                    stats = (state.stats_visible and state.stats_overlay and state.stats_overlay.data) or '',
                    statsVisible = state.stats_visible, connection = state.connection_path_str,
                    failure = state.playback_failure_visible, focus = state.playback_failure_focus or '',
                    actions = actions, width = state.osd_width, height = state.osd_height,
                    panelRight = (r.x or 0) + (r.w or 0), panelBottom = (r.y or 0) + (r.h or 0),
                    cardTop = state.playback_failure_rect and state.playback_failure_rect.y or -1,
                    cardBottom = state.playback_failure_rect and (state.playback_failure_rect.y + state.playback_failure_rect.h) or -1 }))
            end)
            mp.register_script_message('dc-fixture-activate', function()
                invoke_playback_failure_action(state.playback_failure_focus)
            end)
            mp.commandv('script-message', 'silo-dc-fixture-ready')
            """);
        Command(player, "load-script", observer);
        await ready.Task.WaitAsync(TimeSpan.FromSeconds(8));

        await using var fake = new DirectConnectionUiFake(DirectConnectionValues.PathDirectOnly);
        var labelChanges = 0;
        service.ConnectionPathLabelChanged += () => Interlocked.Increment(ref labelChanges);
        Set(service, "_mpv", player);
        service.DirectMedia = fake.Routing;
        fake.Attach();
        var manager = new PlaybackManager(new PlaybackApi(api), new CatalogApi(api), auth, api);
        var clip = Path.Combine(Program.ResultDirectory, "dc-synthetic.y4m");
        GenerateClip(clip, 40);
        try
        {
            var loaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void Loaded() => loaded.TrySetResult();
            player.FileLoaded += Loaded;
            try { player.LoadFile(clip); await loaded.Task.WaitAsync(TimeSpan.FromSeconds(8)); }
            finally { player.FileLoaded -= Loaded; }
            player.Pause(); await Until(() => player.IsPaused && player.GetPropertyFlag("vo-configured"));
            player.SendScriptMessage("osc-set-visibility", "true");
            player.SendScriptMessage("osc-set-stream-info", "Direct Play", "Progressive", "https", "HEVC (direct)", "EAC3 (direct)", "0", "direct");

            foreach (var (width, height) in new[] { (1280, 720), (480, 360) })
            {
                owner.AppWindow.MoveAndResize(new RectInt32(-20000, -20000, width, height));
                video.SynchronizePosition();
                await Wait(state => state.GetProperty("width").GetDouble() > 0 && state.GetProperty("width").GetDouble() <= width + 2 &&
                    state.GetProperty("width").GetDouble() >= width - 40, "The OSC did not follow the window size.");
                var size = $"{width}x{height}";

                // Direct: the service shows direct connections for this server and the session is on the direct path.
                await fake.ForceAsync(DirectConnectionState.Enrolled, null);
                typeof(PlayerService).GetField("_connectionPathLabel", flags)!.SetValue(service, DirectConnectionPathLabel.Direct);
                typeof(PlayerService).GetMethod("SendConnectionPathToOsc", flags)!.Invoke(service, null);
                var direct = await Wait(state => state.GetProperty("connection").GetString() == "Direct", "The Direct label did not reach the OSC.");
                if (!direct.GetProperty("statsVisible").GetBoolean()) player.SendScriptMessage("osc-toggle-stats");
                direct = await Wait(state => Stats(state).Contains("Connection", StringComparison.Ordinal), "Playback info has no Connection row.");
                var stats = Stats(direct);
                Require(stats.IndexOf("Stream type", StringComparison.Ordinal) < stats.IndexOf("Connection", StringComparison.Ordinal),
                    "The Connection row is not beside the stream rows.");
                Require(direct.GetProperty("panelRight").GetDouble() <= width + 1, "Playback info overflows the window.");
                await CaptureDirectConnection(player, $"dc-overlay-direct-{size}.png");

                // The session moves to the regular path: the label change reaches the overlay.
                var before = labelChanges;
                typeof(PlayerService).GetMethod("UpdateConnectionPathLabel", flags)!.Invoke(service, null);
                Require(service.ConnectionPathLabel == DirectConnectionPathLabel.Regular && labelChanges == before + 1, "The label change was not raised.");
                var regular = await Wait(state => state.GetProperty("connection").GetString() == "Regular" && Stats(state).Contains("Regular", StringComparison.Ordinal),
                    "The Regular label did not reach Playback info.");
                await CaptureDirectConnection(player, $"dc-overlay-regular-{size}.png");

                // A server without the capability document: no row, the overlay as it was.
                await fake.ForceAsync(DirectConnectionState.Off, "unsupported", support: false);
                var none = await Wait(state => state.GetProperty("connection").GetString() == "" && !Stats(state).Contains("Connection", StringComparison.Ordinal),
                    "The Connection row stayed for a server without direct connections.");
                await CaptureDirectConnection(player, $"dc-overlay-none-{size}.png");
                player.SendScriptMessage("osc-toggle-stats");
                await Wait(state => !state.GetProperty("statsVisible").GetBoolean(), "Playback info did not close.");

                // direct_only stop after first output: the OSC failure card offers Switch to Automatic.
                await fake.ForceAsync(DirectConnectionState.Enrolled, null);
                fake.Routing.SetConnectionPath(DirectConnectionValues.PathDirectOnly);
                Require(fake.Routing.IsDirectOnly, "The fixture could not set Direct only.");
                Set(service, "_playbackManager", manager);
                Set(service, "_transportHasFirstOutput", true);
                typeof(PlayerService).GetMethod("EnterPlaybackTerminalState", flags)!.Invoke(service,
                    [fake.Routing.DirectOnlyTerminal("path_none"), 42d, PlayerService.DirectPathUnavailableRecoveryReason, true, new PlaybackStartResponse()]);
                var stopped = typeof(PlayerService).GetField("_playbackTerminalState", flags)!.GetValue(service)!;
                Require((string)stopped.GetType().GetProperty("Trigger")!.GetValue(stopped)! == "viewer-retry",
                    "Retry after a direct_only stop would not start a fresh attempt.");
                var card = await Wait(state => state.GetProperty("failure").GetBoolean() && state.GetProperty("actions").GetArrayLength() == 3,
                    "The direct_only failure card did not offer three actions.");
                var actions = card.GetProperty("actions").EnumerateArray().ToList();
                Require(string.Join(",", actions.Select(a => a.GetProperty("action").GetString())) == "switch_automatic,retry,exit" &&
                    card.GetProperty("focus").GetString() == "switch_automatic", "The failure card actions or focus differ.");
                foreach (var action in actions)
                    Require(action.GetProperty("x").GetDouble() >= 0 && action.GetProperty("x").GetDouble() + action.GetProperty("w").GetDouble() <= width + 1,
                        "A failure card action overflows the window.");
                var stacked = actions[0].GetProperty("y").GetDouble() < actions[1].GetProperty("y").GetDouble();
                Require(stacked == (width < 560), $"The failure card layout at {size} is {(stacked ? "stacked" : "one row")}.");
                Require(card.GetProperty("cardTop").GetDouble() >= 0 && card.GetProperty("cardBottom").GetDouble() <= height + 1,
                    $"The failure card does not fit the {size} window.");
                await CaptureDirectConnection(player, $"dc-failure-switch-{size}.png");

                player.SendScriptMessage("dc-fixture-activate");
                await Until(() => fake.Routing.ConnectionPath == DirectConnectionValues.PathAutomatic &&
                    fake.Persisted.LastOrDefault() == DirectConnectionValues.PathAutomatic);
                Require(intents.Contains("silo-playback-switch-automatic") && service.ConnectionPath == DirectConnectionValues.PathAutomatic,
                    "Switch to Automatic did not save Automatic through the player.");
                typeof(PlayerService).GetMethod("ClearPlaybackTerminalState", flags)!.Invoke(service, null);
                Set(service, "_playbackManager", null);
                await Wait(state => !state.GetProperty("failure").GetBoolean(), "The failure card did not clear.");
            }
            Program.Log("PASS: direct connections in the actual OSC: Playback info Connection row with Direct, label change to Regular, no row for a server without the feature; direct_only failure card offers Switch to Automatic (one row at 1280, stacked at 480) and its intent saves Automatic through PlayerService. dc-overlay/dc-failure screenshots at 1280x720 and 480x360. Retry after the switch is the existing viewer retry, not exercised here (no session).");
        }
        finally
        {
            Set(service, "_playbackManager", null);
            manager.Dispose();
            service.DirectMedia = null;
            Set(service, "_mpv", null);
            service.Dispose();
        }

        async Task<JsonElement> Query()
        {
            var request = Guid.NewGuid().ToString("N");
            var receiver = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
            pending[request] = receiver;
            try { player.SendScriptMessage("dc-fixture-query", request); return await receiver.Task.WaitAsync(TimeSpan.FromSeconds(4)); }
            finally { pending.TryRemove(request, out _); }
        }
        async Task<JsonElement> Wait(Func<JsonElement, bool> condition, string failure)
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            while (true)
            {
                var state = await Query();
                if (condition(state)) return state;
                if (watch.Elapsed > TimeSpan.FromSeconds(6)) throw new InvalidOperationException(failure);
                await Task.Delay(50);
            }
        }
        static string Stats(JsonElement state) => state.GetProperty("stats").GetString() ?? "";
    }

    private static async Task CaptureDirectConnection(MpvPlayer player, string name)
    {
        await Task.Delay(150);
        Command(player, "screenshot-to-file", Path.Combine(Program.ResultDirectory, name), "window");
    }
}
