using System.Text.Json;

/// <summary>
/// A live channel's playback information, in the same shell, relay and libmpv as the rest of the live
/// player's test: the button under the channel's card, the panel with what the server says of the session
/// and what the player measures, over the picture and over the cover, wide, narrow and low.
/// </summary>
internal static partial class LiveTvPlaybackNativeFixture
{
    private const int KeyI = 0x49;

    internal static async Task RunInfoAsync()
    {
        using var server = new LiveTvPlaybackServer(
        [
            new("a", "Harbour One", "5.1", "blue", 210) { Program = "The Lighthouse" },
            new("b", "Garden", "6", "green", 100) { Program = "The Kitchen Garden", OpensIn = 1.5 },
            new("c", "News Now", "7", "red", 0) { Program = "Evening Report", Hangs = true },
        ], await LogoAsync());
        await WatchAsync(server, viewer => viewer.RunInfoAsync());
    }

    private sealed partial class Viewer
    {
        internal Task RunInfoAsync() => StepsAsync(TheButtonStandsUnderTheCard, ThePanelSaysWhatIsNotKnownYet, WhatTheServerDoesFillsThePanel, NarrowAndLowWindows,
            ItClosesByItsCloseKeyAndEscape, AnotherChannelClosesIt, ItStandsOnTheCover, NothingOfTheLibraryWasAsked, NoAddressWasLogged);

        // What the panel was last drawn with, as it is handed to the screen reader.
        private volatile IReadOnlyDictionary<string, string> _rows = new Dictionary<string, string>();

        private const string Transcoded = """
            {"method":"transcode",
             "source":{"input":"ts","video_codec":"mpeg2video","video_profile":"main","video_level":40,"width":1920,"height":1080,"frame_rate":29.97,
                       "interlaced":true,"bit_depth":8,"chroma":"4:2:0","audio_codec":"ac3","audio_channels":6,"audio_sample_rate":48000,"bitrate_kbps":12500},
             "video":{"action":"transcode","codec":"h264","width":1280,"height":720,"deinterlaced":true,"scaled":true},
             "audio":{"action":"transcode","codec":"aac","channels":2},
             "reasons":[{"code":"video_codec_not_h264","value":"mpeg2video"},{"code":"interlaced"},{"code":"copy_unsafe","value":"open_gop"}],
             "health":{"restarts":0,"reconnects":1,"speed":1.0,"encoder_fps":59.9,"output_bitrate_kbps":4210},
             "measured_at":"2026-01-02T09:00:00.000Z"}
            """;

        private void ReadRows()
        {
            Mpv.ScriptMessageReceived += message =>
            {
                if (message is not ["silo-stats-panel-rows", "open" or "update", var json]) return;
                var rows = new Dictionary<string, string>();
                using var document = JsonDocument.Parse(json);
                foreach (var section in document.RootElement.EnumerateArray())
                    foreach (var row in section.GetProperty("rows").EnumerateArray())
                        rows[row.GetProperty("id").GetString()!] = row.GetProperty("value").GetString()!;
                _rows = rows;
            };
        }

        private async Task<IReadOnlyDictionary<string, string>> WaitForRows(Func<IReadOnlyDictionary<string, string>, bool> ready, string message)
        {
            var rows = _rows;
            await Until(() => ready(rows = _rows), message);
            return rows;
        }

        private Task<State> PanelOpen(string message = "The panel did not come.")
            => screen.Until(state => state.Rects.ContainsKey("stats_panel"), message);

        private Task<State> PanelClosed(string message = "The panel did not close.")
            => screen.Until(state => !state.Rects.ContainsKey("stats_panel"), message);

        private static bool Apart(Rect a, Rect b) => a.X + a.W <= b.X || b.X + b.W <= a.X || a.Y + a.H <= b.Y || b.Y + b.H <= a.Y;

        private async Task TheButtonStandsUnderTheCard()
        {
            ReadRows();
            await OpenAsync("a");
            var state = await screen.ShowControls();
            Require(state.Rects.TryGetValue("btn_live_info", out var button), "A channel that plays has no information button.");
            var card = state.Rects["btn_live_up"];
            Require(button.Y >= card.Y + card.H && button.Y == 80 && button.X + button.W == state.Width - 32 && button.W == 44 && button.H == 44,
                $"The button is at {button}, not under the card at {card}.");
            Require(!state.Rects.ContainsKey("stats_panel"), "The panel was open by itself.");
            Program.Log("PASS: a channel that plays has the information button under its card, at the right.");
        }

        private async Task ThePanelSaysWhatIsNotKnownYet()
        {
            var before = await screen.ShowControls();
            await ClickAsync("btn_live_info");
            var state = await PanelOpen();
            var rows = await WaitForRows(r => r.GetValueOrDefault("live.stream.method") == "Not known yet" && r["live.player.bufferAhead"].EndsWith(" s", StringComparison.Ordinal),
                "The panel did not say that nothing is known yet.");
            string Row(string id) => rows[id];
            Require(Row("live.player.video") == "640×352" && Row("live.player.size").StartsWith("1440×", StringComparison.Ordinal) && Row("live.player.dropped").Length > 0
                && Row("live.player.behindLive").EndsWith(" s", StringComparison.Ordinal) && Row("live.support.session") == server.Latest.Id,
                $"What the player measures is not said: {Row("live.player.video")}, {Row("live.player.size")}, {Row("live.player.behindLive")}, {Row("live.support.session")}.");
            foreach (var name in new[] { "btn_exit", "btn_live_up", "btn_live_info", "btn_play", "btn_live", "btn_fullscreen" })
                Require(before.Rects[name] == state.Rects[name], $"{name} moved from {before.Rects[name]} to {state.Rects[name]} as the panel opened.");
            // The rows are handed over before mpv has drawn them.
            await Task.Delay(700);
            await screen.CaptureAsync("live-info-not-yet.png");
            Program.Log("PASS: without the session's playback member the panel says it is not known yet, with the player's own figures and the session.");
        }

        private async Task WhatTheServerDoesFillsThePanel()
        {
            var session = server.Latest;
            server["a"].Playback = JsonDocument.Parse(Transcoded).RootElement.Clone();
            var rows = await WaitForRows(r => r.GetValueOrDefault("live.stream.method") == "Transcode", "A heartbeat did not bring what the server does.");
            string Row(string id) => rows[id];
            Require(Row("live.stream.why.2").StartsWith("Passing this stream through failed", StringComparison.Ordinal) && Row("live.source.video") == "MPEG-2 Main 4.0"
                && Row("live.health.encoder") == "59.9 fps" && Row("live.source.sampleRate") == "48,000 Hz", "The rows are not the session's: " + Row("live.source.video"));
            // The controls stay while the panel is open, long after they would have gone.
            await Task.Delay(5_000);
            var state = await screen.QueryAsync();
            Require(await screen.ShowsExitAsync(), "The controls left an open panel.");
            var panel = state.Rects["stats_panel"];
            Require(panel.X == 32 && panel.Y == 80 && panel.W == 352 && panel.Y + panel.H <= state.Rects["btn_play"].Y - 100, $"The panel is at {panel}.");
            Require(Apart(panel, state.Rects["btn_exit"]) && Apart(panel, state.Rects["btn_live_info"]) && Apart(panel, state.Rects["btn_live_up"]), $"The panel covers a control: {panel}.");
            await screen.CaptureAsync("live-info-wide.png");
            // The wheel reaches the rows below.
            var at = new IntPtr((int)(panel.Y + panel.H / 2) << 16 | (int)(panel.X + panel.W / 2));
            SendMessageW(screen.Video.Hwnd, 0x0200, IntPtr.Zero, at);
            var volume = Mpv.GetPropertyDouble("volume");
            for (var turn = 0; turn < 8; turn++) Mpv.SendKeypress("WHEEL_DOWN");
            await Task.Delay(500);
            await screen.CaptureAsync("live-info-wide-scrolled.png");
            Require((await screen.QueryAsync()).Rects["stats_panel"] == panel && server.Latest == session && session.MasterReads == 1,
                "Scrolling moved the panel or loaded the stream.");
            Program.Log($"PASS: the server's facts and reasons fill the panel, which holds the controls, stands top left above the channel's head and keeps its place (volume {volume:0}).");
        }

        private async Task NarrowAndLowWindows()
        {
            foreach (var (width, height, name) in new[] { (620, 900, "live-info-narrow.png"), (1000, 480, "live-info-low.png"), (1000, 640, "live-info-medium.png") })
            {
                window.AppWindow.ResizeClient(new(width, height));
                var state = await screen.Until(state => Math.Abs(state.Width - width) < 2 && state.Rects.TryGetValue("stats_panel", out var p) && p.X + p.W <= width
                    && (height < 512 ? p.X > width / 2 - 1 : p.X <= 32), $"The panel did not follow the window to {width}x{height}.");
                await Task.Delay(1_300);
                state = await screen.QueryAsync();
                var panel = state.Rects["stats_panel"];
                Require(panel.Y == 80 && panel.Y + panel.H <= height && Apart(panel, state.Rects["btn_exit"]) && Apart(panel, state.Rects["btn_live_info"])
                    && Apart(panel, state.Rects["btn_live_up"]), $"At {width}x{height} the panel covers a control: {panel}.");
                await screen.CaptureAsync(name);
            }
            window.AppWindow.ResizeClient(new(1440, 900));
            await screen.Until(state => state.Width > 1200 && state.Rects.TryGetValue("stats_panel", out var p) && p.X == 32 && p.W == 352, "The panel did not come back.");
            Program.Log("PASS: in a narrow, a low and a middle window the panel stays clear of the controls, beside the channel's lines where the window is low.");
        }

        private async Task ItClosesByItsCloseKeyAndEscape()
        {
            await ClickAsync("stats_close");
            await PanelClosed();
            _rows = new Dictionary<string, string>();
            Press(KeyI);
            await PanelOpen("The I key did not open the panel.");
            await WaitForRows(r => r.GetValueOrDefault("live.stream.method") == "Transcode", "The panel opened again without its rows.");
            Press(KeyI);
            await PanelClosed("The I key did not close the panel.");
            Press(KeyI);
            await PanelOpen("The I key did not open the panel again.");
            Mpv.SendKeypress("ESC");
            await PanelClosed("Escape did not close the panel.");
            await Task.Delay(300);
            Require(service.IsLiveTv && server.Latest.EndReason == null, "Escape left the channel with the panel.");
            Program.Log("PASS: the panel closes by its Close, by the I key and by Escape, which leaves the channel on.");
        }

        private async Task AnotherChannelClosesIt()
        {
            Press(KeyI);
            await PanelOpen();
            Press(PageUp);
            await screen.Until(state => state.Cover && !state.Rects.ContainsKey("stats_panel"), "The panel stayed over another channel's opening.");
            await Watching("b");
            var state = await screen.ShowControls();
            Require(!state.Rects.ContainsKey("stats_panel") && state.Rects.ContainsKey("btn_live_info"), "The next channel does not start with its button and a closed panel.");
            Program.Log("PASS: another channel closes the panel, and has its own button once it plays.");
        }

        private async Task ItStandsOnTheCover()
        {
            var asked = server.Count("POST", "/api/v2/tv/channels/c/session");
            Press(PageUp);
            await Until(() => server.Count("POST", "/api/v2/tv/channels/c/session") > asked && server.Latest.ChannelId == "c", "No session was started.");
            await screen.Until(state => state.Cover && state.Name == "News Now" && state.Rects.ContainsKey("btn_live_info"), "The cover of a session that plays has no button.");
            await ClickAsync("btn_live_info");
            await PanelOpen("The panel did not open on the cover.");
            await Task.Delay(1_500);
            var state = await screen.QueryAsync();
            Require(state.Cover && state.Rects.ContainsKey("stats_panel"), "The cover or the panel went.");
            await screen.CaptureAsync("live-info-cover.png");
            Program.Log("PASS: over the cover of a session that plays, the button and the panel are there.");
        }
    }
}
