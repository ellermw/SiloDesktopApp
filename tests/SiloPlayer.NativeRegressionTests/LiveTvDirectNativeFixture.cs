using System.Diagnostics;
using System.Globalization;
using SiloPlayer.Services;
using static LiveTvPlaybackServer.DirectSource;

internal static partial class LiveTvPlaybackNativeFixture
{
    internal static async Task RunDirectAsync()
    {
        using var server = new LiveTvPlaybackServer(
        [
            new("air", "Harbour One", "5.1", "blue", 210)
            {
                Program = "The Lighthouse", OpensIn = 1, Source = Broadcast, Rewind = 90,
                Captions = () => LiveTvCaptions.Rolling("THE FERRY IS DUE.", "HERE SHE COMES."),
                Playback = new
                {
                    method = "copy",
                    source = new { input = "ts", video_codec = "mpeg2video", width = 480, height = 288, interlaced = true, audio_codec = "ac3", audio_channels = 6 },
                    video = new { action = "copy", codec = "mpeg2video", width = 480, height = 288 },
                    audio = new { action = "copy", codec = "ac3", channels = 6 },
                },
            },
            new("garden", "Garden", "6", "green", 100) { Program = "The Kitchen Garden", Source = Avc },
            new("news", "News Now", "7", "red", 0) { Program = "Evening Report", Source = MissingRoute },
        ], await LogoAsync()) { GivesDirect = true, HoldsReads = true, GivesHevc = true };
        await WatchAsync(server, viewer => viewer.DirectEveningAsync());
    }

    private sealed partial class Viewer
    {
        private static string RewindCache => Path.Combine(Program.ResultDirectory, "LiveTvRewind");

        internal async Task DirectEveningAsync()
        {
            // The later checks act on the session and player that the earlier ones leave running.
            try
            {
                await OriginalPictureAndSound();
                await DirectCaptionsAndInformation();
                await DirectPauseRewindAndLive();
                await DirectRedialAndEnd();
                await DirectChannelChanges();
                await DirectDock();
                await CloseDirect();
                await NothingOfTheLibraryWasAsked();
                await NoAddressWasLogged();
            }
            catch
            {
                try { await screen.CaptureAsync("failed-live-direct.png"); } catch { }
                throw;
            }
        }

        private async Task OriginalPictureAndSound()
        {
            var elapsed = Stopwatch.StartNew();
            await OpenAsync("air");
            var session = server.Latest;
            var forms = StartOf(session).GetProperty("client_capabilities");
            Require(forms.TryGetProperty("direct", out var direct) && direct.GetProperty("interlaced").GetBoolean() &&
                !forms.TryGetProperty("quick_start", out _) && !forms.TryGetProperty("max_bitrate", out _), "The start did not declare direct correctly.");
            Require(session.Direct && session.StreamReads == 1 && session.MasterReads == 0, "The player did not start on the transport stream.");
            Require(server.Calls.Any(call => call.Method == "GET" && call.Path.EndsWith("/" + session.Id) && call.Query == "?wait_seconds=10"),
                "The player never asked the server to wake it as soon as the session was ready.");
            var video = Mpv.GetPropertyText("video-format");
            var audio = Mpv.GetPropertyText("audio-codec-name");
            var channels = Mpv.GetPropertyDouble("audio-params/channel-count");
            Require(video == "mpeg2video" && audio == "ac3" && channels == 6 && Mpv.GetPropertyDouble("audio-pts") > 1,
                $"The source was not decoded in its original form ({video}, {audio}, {channels} channels).");
            Require(Mpv.GetPropertyText("vid") == "1" && Mpv.GetPropertyText("aid") == "1", "The first picture and sound were not selected.");
            Require(Window.Direct && Position is >= 9.5 and < 15, $"The channel skipped the beginning of the source buffer ({Position:0.00}).");
            var hud = await screen.ShowControls();
            Require(hud.AtLive && hud.Bar.Seekable && hud.Rects.ContainsKey("btn_live_up"), "The live controls or rewind allowance are missing.");
            Program.Log($"PASS: held start, original interlaced MPEG-2 and six-channel AC-3, one stream request, first checked moving picture after {elapsed.ElapsedMilliseconds} ms including the scripted start.");
        }

        private async Task DirectCaptionsAndInformation()
        {
            var tracks = Mpv.GetEmbeddedSubtitleTracks();
            var selected = Mpv.GetPropertyText("sid");
            Require(tracks.Any(t => t.Id.ToString(CultureInfo.InvariantCulture) == selected && t.Codec == "eia_608") &&
                tracks.Any(t => t.Id == 1 && t.Codec == "dvb_subtitle"),
                $"Wrong caption selection ({selected}, tracks {string.Join(", ", tracks.Select(t => $"{t.Id} {t.Codec}"))}).");
            await Until(() => Mpv.GetPropertyText("sub-text") is { Length: > 3 }, "The in-band 608 service was not decoded.");
            var before = await screen.ShowControls();
            Require(before.Rects.ContainsKey(CaptionsButton) && before.Captions.Length == 0, "There was no captions choice, or it was on before being asked.");
            await ClickAsync(CaptionsButton);
            var after = await screen.Until(ShowsCaptions, "The direct captions did not appear.");
            foreach (var name in new[] { "btn_exit", "btn_live_up", "btn_live_down", CaptionsButton })
                Require(before.Rects[name] == after.Rects[name], name + " moved when the captions appeared.");
            await CaptureCaptions(after, "live-direct-wide.png");
            window.AppWindow.ResizeClient(new(620, 480));
            await screen.Until(s => s.Width < 700 && s.Rects.ContainsKey(CaptionsButton), "The controls did not fit the narrow player.");
            await screen.ShowControls();
            var narrow = await screen.Until(ShowsCaptions, "The narrow player lost captions.");
            await CaptureCaptions(narrow, "live-direct-narrow.png");
            window.AppWindow.ResizeClient(new(1440, 900));
            await screen.Until(s => s.Width > 1200, "The channel did not return to the wide player.");
            ReadRows();
            Press(KeyI);
            var panel = (await PanelOpen()).Rects["stats_panel"];
            var rows = await WaitForRows(r => r.GetValueOrDefault("live.stream.method") == "Direct Play", "Playback information did not show Direct Play.");
            Require(rows["live.stream.video"].Contains("MPEG-2") && rows["live.stream.audio"].Contains("AC-3"), "The panel lost the source codecs.");
            await CaptureOverlay("live-direct-info.png", new(panel.X + 12, panel.Y + 10, panel.W - 24, 140), 200);
            Press(KeyI);
            await PanelClosed();
            Program.Log("PASS: 608 captions from the video instead of DVB subtitles, stable controls wide and narrow, original picture and sound in playback information.");
        }

        private static bool ShowsCaptions(State state) => state.ControlsUp && LinesOf(state) is { Length: 2 } lines &&
            lines[0].Text.Length > 3 && lines[0].Y > 60 && lines[1].Y < state.HeadTop;

        private Task CaptureCaptions(State state, string name)
        {
            var line = LinesOf(state)[0];
            return CaptureOverlay(name, new(line.X, line.Y - 12, 160, 24), 120);
        }

        // The script publishes layout before Windows has the new frame. Wait for the light text
        // (or thumb) against this sample's dark background and save that very frame.
        private async Task CaptureOverlay(string name, Rect area, int minimum)
        {
            for (var clock = Stopwatch.StartNew(); ; await Task.Delay(40))
            {
                var (pixels, width, height) = await Task.Run(screen.Shot);
                var light = 0;
                for (var y = Math.Max(0, (int)area.Y); y < Math.Min(height, area.Y + area.H); y++)
                    for (var x = Math.Max(0, (int)area.X); x < Math.Min(width, area.X + area.W); x++)
                    {
                        var p = (y * width + x) * 4;
                        if (pixels[p + 1] > 205 && pixels[p + 2] > 205 && pixels[p] > 190) light++;
                    }
                if (light >= minimum)
                {
                    await Screen.SaveAsync(name, pixels, width, height);
                    return;
                }
                Require(clock.Elapsed.TotalSeconds < 6, $"The overlay in {name} was not drawn at {area}.");
            }
        }

        private async Task DirectPauseRewindAndLive()
        {
            var session = server.Latest;
            await Until(() => Position > 17, "The channel never played far enough to rewind.");
            Press(Space);
            await Until(() => Mpv.IsPaused && service.IsPaused, "The direct picture did not pause.");
            var paused = Position;
            var sent = session.SecondsSent;
            await Until(() => session.SecondsSent >= sent + 2 && Window.End >= sent + 11, "The player stopped reading while paused.");
            Require(Math.Abs(Position - paused) < 0.2, "The paused picture moved.");
            var requests = session.StreamReads;
            service.LiveChannelForTests()!.SeekBehind(6);
            await Until(() => Mpv.IsPaused && !Seeking && Position > 9.5 && Position < paused - 1, "A paused rewind did not show an earlier picture.");
            var back = Position;
            Require(session.StreamReads == requests && server.Latest == session, "Rewind touched the live source.");
            await screen.ShowControls();
            var rewound = await screen.Until(s => !s.AtLive && s.Bar.Forward && s.Bar.Behind >= 4 &&
                Math.Abs(s.Bar.Behind - (Window.End - (Window.HoldBack ?? 0) - back)) <= 2 &&
                Math.Abs(s.Bar.Thumb - (s.Bar.To - (s.Bar.To - s.Bar.From) * s.Bar.Behind / 90)) < 1,
                "The rewind bar did not follow the picture.");
            await CaptureOverlay("live-direct-rewind.png", new(rewound.Bar.Thumb - 6, rewound.Bar.Y - 6, 12, 12), 60);
            Press(Space);
            await Until(() => !Mpv.IsPaused && Position > back + 0.3, "Play did not resume the earlier picture.");
            service.LiveChannelForTests()!.GoLive();
            await Until(() => session.StreamReads == requests + 1 && Position > paused + 1, "Go live did not ask for a fresh stream.");
            await Watching("air");
            await screen.Until(s => s.AtLive, "The controls stayed behind after going live.");
            Require(server.Started.Count == 1, "Moving through the stream changed the session.");
            Program.Log("PASS: pause keeps reading, rewind on the paused picture uses only local pieces, Play and Go live return to the same session.");
        }

        private async Task DirectRedialAndEnd()
        {
            var session = server.Latest;
            var count = session.StreamReads;
            var end = Window.End;
            session.EndBody = true;
            await Until(() => session.StreamReads == count + 1 && Window.End > end + 6, "The stream did not reopen when the body ended.");
            await Until(() => Position > end + 1, "The decoder did not cross the new transport clock.", 16);
            Require(server.Latest == session && !Mpv.IsPaused && !session.Changed, "The clock change restarted the session.");
            Program.Log("PASS: a body end redials on the same session, and picture and sound run across the clock reset.");

            session.Changed = true;
            session.EndBody = true;
            await Until(() => session.Gone == 1 && server.Latest != session, "The stream's 410 did not lead to a new session.", 12);
            await Watching("air");
            Require(server.Calls.Any(call => call.Method == "GET" && call.Path.EndsWith("/" + session.Id) && call.Query == ""),
                "The player did not read the ended session for the reason.");
            Require(server.Latest.Direct && server.Latest.StreamReads == 1, "The new session did not show the source.");
            Program.Log("PASS: a stream 410 reads the end reason, and source_changed starts the channel again.");
        }

        private async Task DirectChannelChanges()
        {
            var air = server.Latest;
            Press(PageUp);
            await Watching("garden");
            var garden = server.Latest;
            Require(garden.Direct && garden.MasterReads == 0 && Mpv.GetPropertyText("video-format") == "h264", "The next source did not play directly.");
            Require(!(await screen.ShowControls()).Bar.Seekable, "A restricted stream had rewind.");
            AssertReleaseBeforeStart(air, "garden");
            await Until(() => !Directory.EnumerateFiles(RewindCache).Any(), "A zero-window channel kept earlier files.");

            Press(PageUp);
            await Watching("news");
            var fallback = server.Latest;
            var missing = server.Started.Single(s => s.ChannelId == "news" && s.Direct);
            AssertReleaseBeforeStart(garden, "news");
            Require(!fallback.Direct && fallback.Replaces == missing.Id && fallback.MasterReads > 0 &&
                !StartOf(fallback).GetProperty("client_capabilities").TryGetProperty("direct", out _),
                "The missing route did not start once more as HLS.");
            Press(PageDown);
            await Watching("garden");
            AssertReleaseBeforeStart(fallback, "garden");
            Require(server.Latest.Direct, "Picking the earlier channel did not restore direct.");
            Press(PageDown);
            await Watching("air");
            Program.Log("PASS: channel up and down release the previous direct or HLS stream first, zero rewind keeps no files, and a missing route falls back to HLS.");
        }

        private void AssertReleaseBeforeStart(LiveTvPlaybackServer.Session previous, string next)
        {
            var calls = server.Calls.ToArray();
            var released = Array.FindIndex(calls, call => call.Method == "DELETE" &&
                call.Path.EndsWith("/" + previous.Id) && call.Query == "?release=true");
            var started = Array.FindIndex(calls, released + 1, call => call.Method == "POST" && call.Path == $"/api/v2/tv/channels/{next}/session");
            Require(released >= 0 && started > released && previous.EndReason == "stopped", "Changing channels did not release the old session before the new start.");
        }

        private async Task DirectDock()
        {
            var session = server.Latest;
            var reads = session.StreamReads;
            Press(NKey);
            await DockedAsync();
            await Until(() => BarChannel == "5.1 Harbour One" && Line == "The Lighthouse", "The dock lost the direct channel or its program.");
            await PictureRuns();
            await CaptureShellAsync("live-direct-dock-wide.png");
            Invoke(PlayOrPause);
            await Until(() => Mpv.IsPaused && service.IsPaused, "The dock did not pause the direct picture.");
            var sent = session.SecondsSent;
            window.AppWindow.ResizeClient(new(620, 700));
            await Until(() => Root.ActualWidth * Root.XamlRoot.RasterizationScale <= 621 && BarFits() && PictureInSlot() &&
                session.SecondsSent > sent, "The narrow dock lost the picture or stopped reading while paused.");
            await CaptureShellAsync("live-direct-dock-narrow.png");
            Invoke(PlayOrPause);
            await Until(() => !Mpv.IsPaused && !service.IsPaused, "The direct picture did not resume in the dock.");
            await OpenAnotherPageAsync("while watching the broadcast");
            await Until(PictureInSlot, "Browsing took the direct picture out of the dock.");
            await PictureRuns();
            window.AppWindow.ResizeClient(new(1440, 900));
            await Until(() => Root.ActualWidth * Root.XamlRoot.RasterizationScale > 1400 && BarFits() && PictureInSlot(),
                "The dock lost the direct picture when the window grew.");
            Invoke(Back);
            await ExpandedAsync("Return to player did not restore the direct broadcast.");
            await Watching("air");
            Require(Window.Direct && server.Latest == session && session.StreamReads == reads && session.MasterReads == 0,
                "Docking or returning replaced the direct broadcast.");
            Program.Log("PASS: a direct channel docks at both widths, keeps reading on pause, resumes and returns from browsing without a new stream or session.");
        }

        private async Task CloseDirect()
        {
            var session = server.Latest;
            Require(Directory.EnumerateFiles(RewindCache).Any(), "The rewind check had no pieces to release.");
            await (Task)Call(window, "DrainPlaybackForCloseAsync")!;
            await Until(() => service.State == PlayerState.Idle && !Directory.EnumerateFiles(RewindCache).Any(), "Closing the player left a rewind file.");
            Require(server.Count("DELETE", "/api/v2/tv/sessions/" + session.Id) == 1, "Closing left the session running.");
            Program.Log("PASS: closing the app drains direct playback, releases the session and leaves no rewind files.");
        }
    }
}
