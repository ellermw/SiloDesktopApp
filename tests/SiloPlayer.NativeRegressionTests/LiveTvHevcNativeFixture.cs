using System.Diagnostics;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using SiloPlayer.Core.Services.LiveTv;
using SiloPlayer.Core.Services.Tv;

/// <summary>
/// The source's own HEVC and HDR in the same shell, relay and libmpv as the rest of the live player's
/// test. A white block goes one place to the right with every picture, so a picture says itself when it
/// was to be shown: that is held against the time mpv shows it at.
/// </summary>
internal static partial class LiveTvPlaybackNativeFixture
{
    internal static async Task RunHevcAsync()
    {
        using var server = new LiveTvPlaybackServer(
        [
            new("a", "Harbour One UHD", "5.1", "blue", 210) { Program = "The Lighthouse", Rewind = 60, Own = new(3840, 2160, Hdr: true) },
            new("b", "Garden", "6", "green", 100) { Program = "The Kitchen Garden", Rewind = 60, Own = new(1280, 720) },
            new("c", "News Now", "7", "red", 0) { Program = "Evening Report" },
            new("d", "Cinema West", "8", "purple", 280) { Program = "Night Train", Own = new(1280, 720, WithoutPictures: true) },
        ]) { GivesHevc = true, MaxBitrateKbps = 60_000 };
        await WatchAsync(server, viewer => viewer.RunHevcAsync());
    }

    private sealed partial class Viewer
    {
        internal Task RunHevcAsync() => StepsAsync(AnHdrChannelComesAsItIs, EveryPictureIsShownWhenItsTimeSays, AnotherEncoderBehindADropoutIsDecoded, FromHdrToSdrWithoutABlackMoment,
            AStreamThatTurnsToH264GoesOn, AChannelWithoutAPictureComesAsH264, NothingOfTheLibraryWasAsked, NoAddressWasLogged);

        private JsonElement StartOf(LiveTvPlaybackServer.Session session)
        {
            var at = server.Started.TakeWhile(started => started != session).Count(started => started.ChannelId == session.ChannelId);
            using var body = JsonDocument.Parse(server.Calls.Where(call => call.Path == $"/api/v2/tv/channels/{session.ChannelId}/session").ElementAt(at).Body);
            return body.RootElement.Clone();
        }

        private async Task AnHdrChannelComesAsItIs()
        {
            var clock = Stopwatch.StartNew();
            await OpenAsync("a");
            var took = clock.ElapsedMilliseconds;
            Require(StartOf(server.Latest).GetProperty("client_capabilities").GetRawText()
                == """{"video_codecs":["hevc"],"dynamic_ranges":["hdr10","hlg"],"max_width":3840,"max_height":2160,"max_bitrate":60000000}""", "The start does not say what the player takes: " + StartOf(server.Latest));
            var picture = $"{Mpv.GetPropertyText("video-format")} {Mpv.GetPropertyDouble("width")}x{Mpv.GetPropertyDouble("height")} {Mpv.GetPropertyText("video-params/pixelformat")} {Mpv.GetPropertyText("video-params/gamma")} {Mpv.GetPropertyText("video-params/primaries")}";
            Require(server.Latest.IsOwn && picture.StartsWith("hevc 3840x2160 ", StringComparison.Ordinal) && picture.EndsWith(" pq bt.2020", StringComparison.Ordinal), "The channel did not come as its source sends it: " + picture);
            Require(Mpv.GetPropertyText("audio-params/samplerate") == "48000" && Mpv.GetPropertyDouble("audio-pts") > 1, "The channel has no sound.");
            var hud = await screen.ShowControls();
            Require(hud.AtLive && hud.Bar.Seekable, "The channel is not at live, or cannot be rewound.");
            await screen.CaptureAsync("live-hevc-hdr.png");
            window.AppWindow.ResizeClient(new(620, 480));
            await screen.Until(state => state.Width < 700, "The video did not follow the window.");
            await Task.Delay(400);
            await screen.ShowControls();
            await screen.CaptureAsync("live-hevc-hdr-narrow.png");
            window.AppWindow.ResizeClient(new(1440, 900));
            await screen.Until(state => state.Width > 1200, "The video did not follow the window back.");
            Program.Log($"PASS: a 4K HDR channel is asked for with what the player takes and comes as it is ({picture}, {Mpv.GetPropertyText("hwdec-current")}), with its sound, after {took} ms.");
        }

        private async Task EveryPictureIsShownWhenItsTimeSays()
        {
            var seen = new List<string>();
            for (var look = 0; look < 3; look++)
            {
                await Watch(0.7);
                seen.Add(await PictureIsInItsPlaceAsync());
            }
            Require(Math.Abs(Mpv.GetPropertyDouble("avsync")) < 0.1, "Sound and picture are apart: " + Mpv.GetPropertyText("avsync"));
            Program.Log($"PASS: pictures that are sent out of order are shown at their own times ({string.Join(", ", seen)}), with their sound.");
        }

        private async Task AnotherEncoderBehindADropoutIsDecoded()
        {
            await OpenAsync("b");
            var session = server.Latest;
            Require(session.IsOwn && Mpv.GetPropertyText("video-params/gamma") == "bt.1886", "The SDR channel did not come as its source sends it.");
            var seam = Window.End;
            session.DropOut(1);
            var last = 0d;
            for (var watched = Stopwatch.StartNew(); Position < seam + 2.2; await Task.Delay(40))
            {
                Require(Position >= last - 0.01 && watched.Elapsed < TimeSpan.FromSeconds(16), $"The picture's time went from {last:0.00} to {Position:0.00} at the dropout, or stood.");
                last = Position;
            }
            var seen = new List<string> { await PictureIsInItsPlaceAsync() };
            // Before it, over it, and back to live: each with the parameter sets of its own encoder.
            foreach (var target in new[] { seam - 21, seam + 1, seam - 9 })
            {
                service.LiveChannelForTests()!.Transport.SeekBehind(Live - target);
                await Until(() => Math.Abs(Position - target) < 3.5 && !Seeking, $"The move to {target:0.0} did not land: {Position:0.0}.");
                await Watch(0.5);
                seen.Add(await PictureIsInItsPlaceAsync());
            }
            service.LiveChannelForTests()!.Transport.GoLive();
            await screen.Until(state => state.AtLive, "Go to live did not.");
            await Until(() => Math.Abs(Live - Position) < 3 && !Seeking, "The picture is not at live.");
            Require(session.MasterReads == 1 && server.Latest == session, "The dropout or a move loaded the stream anew.");
            Program.Log($"PASS: a source that comes back with another encoder plays on without a load, and pictures on both sides of it are whole and in their places ({string.Join(", ", seen)}).");
        }

        private async Task FromHdrToSdrWithoutABlackMoment()
        {
            await OpenAsync("a");
            await Watch(1);
            await using var film = screen.Film();
            await Task.Delay(200);
            Press(PageUp);
            await screen.Until(state => state.Cover && state.Name == "Garden" && state.Copy, "The cover of the next channel did not come up over the last picture.");
            await Task.Delay(250);
            await screen.CaptureAsync("live-hevc-switch-mid.png");
            await Watching("b");
            await Task.Delay(300);
            var frames = await film.StopAsync();
            var dark = frames.Count(frame => frame.Light < 15);
            Require(frames.Count > 20 && dark == 0, $"{dark} of {frames.Count} frames of the switch were dark, down to {frames.Select(frame => frame.Light).DefaultIfEmpty().Min():0}.");
            Require(Mpv.GetPropertyDouble("width") == 1280 && server.Latest.IsOwn, "The next channel's own picture did not come.");
            await PictureIsInItsPlaceAsync();
            await screen.ShowControls();
            await screen.CaptureAsync("live-hevc-sdr.png");
            Program.Log($"PASS: from an HDR channel to an SDR one there is no dark moment in {frames.Count} frames (darkest {frames.Min(frame => frame.Light):0}).");
        }

        private async Task AStreamThatTurnsToH264GoesOn()
        {
            var session = server.Latest;
            var loads = session.MasterReads;
            session.ChangeShape(960, 544);
            await Until(() => Mpv.GetPropertyDouble("width") == 960, "The new shape did not come.", 12);
            await Watching("b");
            Require(Mpv.GetPropertyText("video-format") == "h264" && session.MasterReads == loads + 1 && server.Latest == session, "The stream did not go on as H.264 in the same session.");
            Program.Log("PASS: a stream that turns from HEVC to H.264 is loaded once more on the same session.");
        }

        private async Task AChannelWithoutAPictureComesAsH264()
        {
            var clock = Stopwatch.StartNew();
            await provider.GetRequiredService<ILiveChannelPlayer>().OpenAsync(new("d", auth.SelectedProfileId));
            await Until(() => server.Latest is { ChannelId: "d", IsOwn: true }, "The channel was not asked for as its source sends it.");
            var first = server.Latest;
            while (server.Latest == first)
            {
                var state = await screen.QueryAsync();
                Require(state.Cover && state.Title == "" && !state.Retry, "The wait for the picture was said to be an end: " + state.Title);
                Require(clock.Elapsed < TimeSpan.FromSeconds(24), "The channel without a picture was not given up on.");
                await Task.Delay(100);
            }
            var took = clock.ElapsedMilliseconds;
            await Watching("d");
            var start = StartOf(server.Latest);
            Require(!server.Latest.IsOwn && start.GetProperty("client_capabilities").GetRawText() == "{}" && start.GetProperty("replace_session_id").GetString() == first.Id
                && Mpv.GetPropertyText("video-format") == "h264", "The channel was not started again as H.264: " + start);
            Require(Toasts().Length == 0, "The change was said: " + string.Join(", ", Toasts()));
            // Remembered for as long as the app runs.
            await OpenAsync("c");
            await OpenAsync("d");
            Require(StartOf(server.Latest).GetProperty("client_capabilities").GetRawText() == "{}", "The HEVC that failed was asked for again.");
            await (Task)Call(window, "DrainPlaybackForCloseAsync")!;
            Program.Log($"PASS: a channel whose HEVC gives no picture is started again as H.264 after {took} ms, under the same cover, and comes so the next time.");
        }

        /// <summary>
        /// Pauses, and holds the white block's place against the time mpv says the picture has. A picture
        /// that is shown late, or that was not decoded right, has it somewhere else.
        /// </summary>
        private async Task<string> PictureIsInItsPlaceAsync()
        {
            Press(Space);
            await Until(() => Mpv.IsPaused, "Space did not pause the channel.");
            await Task.Delay(250);
            var at = Position;
            var frame = await Task.Run(() => Mpv.CaptureVideoFrame(4096)) ?? throw new InvalidOperationException("There is no picture to look at.");
            Press(Space);
            await Until(() => !Mpv.IsPaused, "Space did not play the channel on.");
            var columns = frame.Width / LiveTvHevcStream.Block;
            var y = frame.Height / LiveTvHevcStream.Block / 2 * LiveTvHevcStream.Block + LiveTvHevcStream.Block / 2;
            // The least of its colors: white has much of each, and nothing beside it does.
            int Light(int column)
            {
                var pixel = frame.Pixels.AsSpan((y * frame.Width + column * LiveTvHevcStream.Block + LiveTvHevcStream.Block / 2) * 4, 3);
                return Math.Min(pixel[0], Math.Min(pixel[1], pixel[2]));
            }
            var found = Enumerable.Range(0, columns).MaxBy(Light);
            var inSegment = (at - LiveTimelineMap.FirstStart) % LiveTvPlaybackServer.SegmentSeconds;
            var wanted = (int)Math.Round(inSegment * LiveTvHevcStream.PicturesPerSecond) % (int)(LiveTvPlaybackServer.SegmentSeconds * LiveTvHevcStream.PicturesPerSecond);
            Require(found == wanted, $"At {at:0.00} s picture {wanted} of its segment was due, and {found} is shown.");
            return $"{found} at {at:0.00} s";
        }
    }
}
