using System.Diagnostics;
using System.Globalization;
using Microsoft.Extensions.DependencyInjection;
using SiloPlayer.Core.Services.LiveTv;
using SiloPlayer.Core.Services.Tv;
using SiloPlayer.Services;

/// <summary>
/// Pause, rewind and the way back to live, in the same shell, relay and libmpv as the rest of the live
/// player's test. The window lives on the server: most moves go to seconds mpv has not loaded.
/// </summary>
internal static partial class LiveTvPlaybackNativeFixture
{
    private const int Left = 0x25, Right = 0x27, Home = 0x24, End = 0x23;

    internal static async Task RunTimeshiftAsync()
    {
        using var server = new LiveTvPlaybackServer(
        [
            // Half an hour of rewind, four minutes of it filled.
            new("a", "Harbour One", "5.1", "blue", 210) { Program = "The Lighthouse", Rewind = 1800, Held = 240 },
            new("b", "Garden", "6", "green", 100) { Program = "The Kitchen Garden", Rewind = 60 },
            new("c", "News Now", "7", "red", 0) { Program = "Evening Report" },
        ], await LogoAsync());
        await WatchAsync(server, viewer => viewer.RunTimeshiftAsync());
    }

    private sealed partial class Viewer
    {
        internal Task RunTimeshiftAsync() => StepsAsync(TheBarHasLiveAtItsEnd, ASkipMovesThePictureAtOnce, ADragMovesItOnceAndNothingIsLoadedAnew, ASecondPressCanDragTheThumb, EveryMoveLandsAcrossADropout,
            APausedPictureFallsBehindAndIsMoved, AStreamSetUpAnewPicksUpAtLive, APauseLongerThanTheWindowIsSaid, WithoutAWindowTheBarIsFixed, NothingOfTheLibraryWasAsked, NoAddressWasLogged);

        private Timeline? _bar;

        private LiveWindow Window => service.LiveChannelForTests()!.Snapshot().Window ?? throw new InvalidOperationException("The channel has no playlist.");
        private double Position => Mpv.GetPropertyDouble("time-pos");
        /// <summary>Where live plays: three segments before the end.</summary>
        private double Live => Window.End - 3 * LiveTvPlaybackServer.SegmentSeconds;

        private async Task TheBarHasLiveAtItsEnd()
        {
            await OpenAsync("a");
            Require(!server.Calls.Single(call => call.Path == "/api/v2/tv/channels/a/session").Body.Contains("max_timeshift_window_seconds", StringComparison.Ordinal), "The start asks for less than the server's own window.");
            // The first frame the controls are in is measured, and the settled ones after it.
            var first = await screen.ShowControls();
            await Task.Delay(1500);
            var state = await screen.ShowControls();
            _bar = state.Bar;
            Require(state.AtLive && state.Bar is { Seekable: true, Behind: 0, Clock: "", Back: true, Forward: false }, "At live the timeline says something else: " + state.Bar);
            Require(state.Bar.Thumb == state.Bar.To, $"At live the thumb is at {state.Bar.Thumb}, not at the end {state.Bar.To}.");
            foreach (var name in new[] { "btn_play", "btn_live_back", "btn_live_forward", "btn_live", "btn_volume", "btn_fullscreen" })
                Require(first.Rects[name] == state.Rects[name], $"{name} moved from {first.Rects[name]} to {state.Rects[name]}.");
            SameBar(first);
            await screen.CaptureAsync("timeshift-live.png");
            Program.Log("PASS: at live the bar is the window with the thumb at its end, the whole window is asked for, and nothing moves after the first frame.");
        }

        private async Task ASkipMovesThePictureAtOnce()
        {
            var session = server.Latest;
            // What was just seen is still in mpv: this one asks nobody.
            await Task.Delay(9_000);
            var from = Position;
            var ms = await MovesAsync(() => ClickAsync("btn_live_back"), from - 10);
            var state = await screen.Until(state => !state.AtLive && state.Bar.Forward, "The skip did not leave live.");
            Require(state.Bar.Behind is > 8 and < 17 && state.Bar.Clock.StartsWith('−') && state.Bar.Thumb < state.Bar.To, "The timeline does not say how far behind it is: " + state.Bar);
            SameBar(state);
            var key = await MovesAsync(() => { Press(Left); return Task.CompletedTask; }, Position - 10);
            var forward = await MovesAsync(() => ClickAsync("btn_live_back"), Position - 10);
            await MovesAsync(() => { Press(Left); Press(Left); return Task.CompletedTask; }, Position - 20);
            await Watch(1);
            // Thirty seconds on from forty and some behind.
            await MovesAsync(() => { Press(Right); return Task.CompletedTask; }, Position + 30);
            Press(Right);
            await screen.Until(state => state.AtLive && state.Bar.Thumb == state.Bar.To, "A skip past live did not land on it.");
            await Until(() => Math.Abs(Live - Position) < 3, "The picture is not at live after the skip.");
            Require(session.MasterReads == 1 && server.Latest == session, "A skip loaded the stream anew.");
            Program.Log($"PASS: skips by button and arrow key move the picture ({ms}, {key} and {forward} ms), two quick ones count together, and one past live lands on it.");
        }

        private async Task ADragMovesItOnceAndNothingIsLoadedAnew()
        {
            var session = server.Latest;
            var state = await screen.ShowControls();
            Point(state, 1 - 120 / 1794d);
            await Task.Delay(150);
            await screen.CaptureAsync("timeshift-hover.png");
            await using var film = screen.Film();
            await Task.Delay(100);
            var y = (int)state.Bar.Y;
            Mouse(0x0200, At(state, 1), y);
            Mouse(0x0201, At(state, 1), y);
            for (var behind = 20; behind <= 200; behind += 20)
            {
                Mouse(0x0200, At(state, 1 - behind / 1794d), y, held: true);
                await Task.Delay(20);
            }
            var held = await screen.Until(state => state.Bar.Held && state.Bar.Thumb < At(state, 1 - 190 / 1794d), "The thumb does not follow the drag.");
            Require(held.AtLive && Math.Abs(Live - Position) < 3, "The picture moved before the drag ended.");
            await screen.CaptureAsync("timeshift-drag.png");
            var wanted = Live - 200;
            var clock = Stopwatch.StartNew();
            Mouse(0x0202, At(state, 1 - 200 / 1794d), y);
            var thumb = (await screen.QueryAsync()).Bar.Thumb;
            await Until(() => Math.Abs(Position - wanted) < 6 && !Seeking, "The drag did not take the picture back.");
            var took = clock.ElapsedMilliseconds;
            await Watch(2);
            await Task.Delay(300);
            var frames = await film.StopAsync();
            var dark = frames.Count(frame => frame.Light < 60);
            Require(frames.Count > 20 && dark == 0, $"{dark} of {frames.Count} frames were dark while the picture was moved, down to {frames.Min(frame => frame.Light):0}.");
            state = await screen.ShowControls();
            Require(!state.AtLive && !state.Cover && Math.Abs(state.Bar.Thumb - thumb) < 4, $"The thumb went from {thumb} to {state.Bar.Thumb} after the drag.");
            SameBar(state);
            Require(session.MasterReads == 1 && server.Latest == session, "The drag loaded the stream anew.");
            var behindLive = state.Bar.Behind;
            await Watch(3);
            Require(Math.Abs((await screen.QueryAsync()).Bar.Behind - behindLive) < 2, "The distance behind live moves while the picture plays.");
            await screen.ShowControls();
            await screen.CaptureAsync("timeshift-rewound.png");
            window.AppWindow.ResizeClient(new(620, 480));
            await screen.Until(state => state.Width < 700, "The video did not follow the window.");
            await Task.Delay(400);
            await screen.ShowControls();
            await screen.CaptureAsync("timeshift-rewound-narrow.png");
            window.AppWindow.ResizeClient(new(900, 600));
            await screen.Until(state => state.Width is > 800 and < 1000, "The video did not follow the window.");
            await Task.Delay(400);
            await screen.ShowControls();
            await screen.CaptureAsync("timeshift-rewound-middle.png");
            window.AppWindow.ResizeClient(new(1440, 900));
            await screen.Until(state => state.Width > 1200, "The video did not follow the window back.");
            Program.Log($"PASS: a drag moves the picture once, where it ends, {took} ms after the release and without a dark frame in {frames.Count}; the thumb stays where it was let go.");
        }

        private async Task ASecondPressCanDragTheThumb()
        {
            Press(End);
            await screen.Until(state => state.AtLive, "End did not go to live.");
            await Until(() => Math.Abs(Live - Position) < 3 && !Seeking, "The picture is not at live.");
            var state = await screen.ShowControls();
            var y = (int)state.Bar.Y;
            await PressBarAsync(state, 1);
            Mouse(0x0203, At(state, 1), y, held: true); // WM_LBUTTONDBLCLK replaces the second down.
            Mouse(0x0200, At(state, 1 - 60 / 1794d), y, held: true);
            await screen.Until(s => s.Bar.Held && s.Bar.Thumb < At(state, 1 - 50 / 1794d), "The second press did not grab the thumb.");
            var wanted = Live - 120;
            Mouse(0x0202, At(state, 1 - 120 / 1794d), y);
            await Until(() => Math.Abs(Position - wanted) < 6 && !Seeking, "The second press did not seek to the release point.");
        }

        private async Task EveryMoveLandsAcrossADropout()
        {
            var session = server.Latest;
            Press(End);
            await screen.Until(state => state.AtLive, "End did not go to live.");
            await Until(() => Math.Abs(Live - Position) < 3 && !Seeking, "The picture is not at live.");
            var seam = Window.End;
            session.DropOut(1);
            await Watch(9);
            Require(Position > seam - 1, "The dropout was not reached.");
            var landed = new List<string>();
            // Before it, right after it, to the earliest second, and back over it to live.
            foreach (var target in new[] { seam - 40, seam + 0.5, seam - 90 })
            {
                var state = await screen.ShowControls();
                await PressBarAsync(state, 1 - (Live - target) / 1794d);
                await Until(() => Math.Abs(Position - target) < 5 && !Seeking, $"The move to {target:0.0} did not land: {Position:0.0}.");
                landed.Add((Position - target).ToString("+0.0;-0.0", CultureInfo.InvariantCulture));
                await Watch(1.5);
            }
            Press(Home);
            await Until(() => Position < Window.Start + 6 && !Seeking, "Home did not go to the earliest second.");
            await screen.Until(state => !state.Bar.Back && state.Bar.Forward, "There is still somewhere to go back to from the earliest second.");
            await Watch(1);
            await ClickAsync("btn_live");
            await screen.Until(state => state.AtLive && state.Bar.Clock == "", "Go to live did not.");
            await Until(() => Math.Abs(Live - Position) < 3 && !Seeking, "The picture is not at live.");
            await Watch(1);
            Require(session.MasterReads == 1 && server.Latest == session, "A move loaded the stream anew.");
            Program.Log($"PASS: moves before, after and over a dropout land where they were asked for (off by {string.Join(", ", landed)} s), Home goes to the earliest second and Go to live to the end.");
        }

        private async Task APausedPictureFallsBehindAndIsMoved()
        {
            var session = server.Latest;
            Press(Space);
            await Until(() => Mpv.IsPaused, "Space did not pause the channel.");
            var at = Position;
            session.GoBy(40);
            var state = await screen.Until(state => state.Bar.Behind > 38, "The paused picture is not seen to fall behind.");
            Require(!state.AtLive && Math.Abs(Position - at) < 0.1, "The paused picture moved.");
            var first = state.Bar.Behind;
            await screen.Until(state => state.Bar.Behind >= first + 2, "The distance does not count on while it is paused.");
            await screen.ShowControls();
            await screen.CaptureAsync("timeshift-paused.png");
            await MovesAsync(() => { Press(Left); return Task.CompletedTask; }, at - 10, plays: false);
            Require(Mpv.IsPaused, "A skip started the paused picture.");
            Press(Space);
            await Watch(1);
            Require(!(await screen.QueryAsync()).AtLive && Math.Abs(Position - at + 10) < 4, "Play did not go on where the picture stood.");
            Press(End);
            await screen.Until(state => state.AtLive, "End did not go to live.");
            Program.Log("PASS: a paused picture falls behind by the second, is moved without being started, and plays on from there.");
        }

        private async Task AStreamSetUpAnewPicksUpAtLive()
        {
            await Until(() => Math.Abs(Live - Position) < 3 && !Seeking, "The picture is not at live.");
            await Watch(1);
            Press(Left);
            await screen.Until(state => !state.AtLive, "The skip did not leave live.");
            var session = server.Latest;
            var loads = session.MasterReads;
            session.ChangeShape(960, 544);
            await Until(() => Toasts().Any(text => text.Contains("restarted", StringComparison.Ordinal)), "That the stream restarted was not said.", 12);
            await Until(() => Mpv.GetPropertyDouble("width") == 960, "The new shape did not come.", 12);
            await Watching("a");
            var state = await screen.ShowControls();
            Require(state.AtLive && session.MasterReads == loads + 1, "The new stream was not joined at live.");
            SameBar(state);
            Program.Log("PASS: a stream set up anew under a viewer who had gone back picks up at live and says so.");
        }

        private async Task APauseLongerThanTheWindowIsSaid()
        {
            await OpenAsync("b");
            await Watch(2);
            var session = server.Latest;
            Press(Space);
            await Until(() => Mpv.IsPaused, "Space did not pause the channel.");
            // A minute and more, in steps the playlist's readings still overlap in.
            for (var step = 0; step < 2; step++)
            {
                var end = Window.End;
                session.GoBy(40);
                await Until(() => Window.End > end + 38, "The playlist did not go on under the pause.");
            }
            var at = Position;
            Require(at < Window.Start, "The window has not moved past the picture.");
            Press(Space);
            await Until(() => Toasts().Any(text => text.Contains("paused for longer", StringComparison.Ordinal)), "The pause that was too long was not said.");
            await Until(() => Position >= Window.Start && !Seeking, "The picture did not go on from the earliest second.");
            await Watch(1.5);
            Require(!(await screen.QueryAsync()).AtLive && session.MasterReads == 1, "It went somewhere else than the earliest second.");
            await Task.Delay(300);
            await screen.ShowControls();
            await screen.CaptureAsync("timeshift-past-window.png");
            Program.Log("PASS: a pause longer than the window goes on from the earliest second there is and says so.");
        }

        private async Task WithoutAWindowTheBarIsFixed()
        {
            await OpenAsync("c");
            await Watch(1);
            var state = await screen.ShowControls();
            Require(state.AtLive && state.Bar is { Seekable: false, Back: false, Forward: false }, "A channel without rewind offers it: " + state.Bar);
            await screen.CaptureAsync("timeshift-none.png");
            var at = Position;
            Press(Left);
            Press(Home);
            await PressBarAsync(state, 0.5);
            await Task.Delay(1000);
            Require(Position > at + 0.3 && Position < at + 3, "A channel without rewind was moved.");
            await (Task)Call(window, "DrainPlaybackForCloseAsync")!;
            Require(service.State == PlayerState.Idle, "The player did not close.");
            Program.Log("PASS: a channel without rewind has a full, fixed bar, dimmed skips and keys that do nothing.");
        }

        // --- small things

        private bool Seeking => Mpv.GetPropertyText("seeking") == "yes";

        private async Task OpenAsync(string channel)
        {
            await provider.GetRequiredService<ILiveChannelPlayer>().OpenAsync(new(channel, auth.SelectedProfileId));
            await Watching(channel);
        }

        /// <summary>The picture plays on for this long, at its own pace.</summary>
        private async Task Watch(double seconds)
        {
            var from = Position;
            await Until(() => Position >= from + seconds, $"The picture does not play on from {from:0.0}.", seconds + 6);
        }

        /// <summary>Does this and waits until the picture is there. Answers how long that took.</summary>
        private async Task<long> MovesAsync(Func<Task> move, double to, bool plays = true)
        {
            await screen.ShowControls();
            var clock = Stopwatch.StartNew();
            await move();
            await Until(() => Math.Abs(Position - to) < 1.5 && !Seeking, $"The picture did not move to {to:0.0}: it is at {Position:0.0}.");
            var took = clock.ElapsedMilliseconds;
            if (plays) await Watch(0.2);
            Require(took < 2_500, $"The picture took {took} ms to move.");
            return took;
        }

        /// <summary>The bar never changes its length or place, whatever is said beside it.</summary>
        private void SameBar(State state)
            => Require(_bar == null || (state.Bar.From, state.Bar.To, state.Bar.Y) == (_bar.From, _bar.To, _bar.Y), $"The bar moved: {_bar} to {state.Bar}.");

        private static double At(State state, double share) => state.Bar.From + (state.Bar.To - state.Bar.From) * share;

        private void Point(State state, double share)
            => Mpv.SendScriptMessage("fixture-live-point", At(state, share).ToString("0.0", CultureInfo.InvariantCulture), state.Bar.Y.ToString("0.0", CultureInfo.InvariantCulture));

        private void Mouse(uint message, double x, int y, bool held = false)
            => SendMessageW(screen.Video.Hwnd, message, new(held || message == 0x0201 ? 1 : 0), new IntPtr(y << 16 | (int)Math.Round(x)));

        private async Task PressBarAsync(State state, double share)
        {
            Mouse(0x0200, At(state, share), (int)state.Bar.Y);
            Mouse(0x0201, At(state, share), (int)state.Bar.Y);
            await Task.Delay(40);
            Mouse(0x0202, At(state, share), (int)state.Bar.Y);
        }
    }
}
