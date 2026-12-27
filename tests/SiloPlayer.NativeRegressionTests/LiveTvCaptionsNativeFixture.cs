using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;

/// <summary>
/// A channel's closed captions, in the same shell, relay and libmpv as the rest of the live player's test:
/// CEA-608 inside pictures made in code (<see cref="LiveTvCaptions"/>), read by the bundled decoder and
/// drawn by the real controls in a look the server gives.
/// </summary>
internal static partial class LiveTvPlaybackNativeFixture
{
    private const int KeyC = 0x43;
    private const string CaptionsButton = "btn_live_extra_1";

    internal static async Task RunCaptionsAsync()
    {
        using var server = new LiveTvPlaybackServer(
        [
            new("a", "Harbour One", "5.1", "blue", 210)
            {
                Program = "The Harbour News", Rewind = 120, CaptionServices = ["CC1", "SERVICE1"],
                Captions = () => LiveTvCaptions.Rolling(">> GOOD EVENING, AND WELCOME.", "THE FERRY IS LATE AGAIN.", ">> HOW LATE IS IT?", "FORTY MINUTES, THEY SAY."),
            },
            new("b", "Garden", "6", "green", 100) { Program = "The Kitchen Garden", Size = (720, 576) },
            new("c", "Cinema West", "8", "purple", 280)
            {
                Program = "Night Train", CaptionServices = ["CC1"],
                Captions = () => LiveTvCaptions.Standing([(13, 0, ">> Is it far?"), (14, 8, "- Not at all."), (15, 8, "It is a short walk.")], [(14, 4, "The last train"), (15, 4, "left an hour ago.")]),
            },
            // The server has not found them yet as it opens.
            new("d", "Arena Sports", "10", "teal", 170) { Program = "The Final", Captions = () => LiveTvCaptions.Standing([(1, 0, "[APPLAUSE]"), (2, 4, "Thank you.")]) },
        ], await LogoAsync())
        {
            SubtitleLook = new { fontSize = "large", fontFamily = "sans-serif", fontColor = "#ffff00", textOpacity = 100, backgroundStyle = "box", backgroundColor = "#000000", backgroundOpacity = 75, position = "bottom" },
        };
        await WatchAsync(server, viewer => viewer.RunCaptionsAsync());
    }

    private readonly record struct CaptionLine(double X, double Y, string Text);

    [GeneratedRegex(@"\\an4\\q2\\pos\(([\d.]+),([\d.]+)\)[^}]*\}([^\n]*)")]
    private static partial Regex CaptionLines();

    private static CaptionLine[] LinesOf(State state) => [.. CaptionLines().Matches(state.Captions).Select(line => new CaptionLine(
        double.Parse(line.Groups[1].Value, CultureInfo.InvariantCulture), double.Parse(line.Groups[2].Value, CultureInfo.InvariantCulture), line.Groups[3].Value))];

    private sealed partial class Viewer
    {
        internal Task RunCaptionsAsync() => StepsAsync(TheCaptionsButtonTurnsThemOn, CaptionsAreTypedWithoutMoving, CaptionsStandClearOfTheControls, TheKeyTurnsCaptionsOffAndOn,
            CaptionsGoOnAfterASkip, TheChoiceGoesFromChannelToChannel, CaptionsFoundLaterAreDrawn, NothingOfCaptionsOutlivesTheChannel, NothingOfTheLibraryWasAsked, NoAddressWasLogged);

        private async Task TheCaptionsButtonTurnsThemOn()
        {
            await OpenAsync("a");
            // They are read from the start, and nobody draws them.
            await Until(() => Mpv.GetPropertyText("sub-text") is { Length: > 3 }, "mpv does not read the captions.");
            var off = await screen.ShowControls();
            Require(off.Rects.ContainsKey(CaptionsButton) && off.Captions == "" && Mpv.GetPropertyText("sub-visibility") == "no", "Captions are drawn before they are asked for.");
            await screen.CaptureAsync("captions-off.png");
            await ClickAsync(CaptionsButton);
            var on = await screen.Until(state => LinesOf(state).Length == 2, "The button did not turn the captions on.");
            Require(Mpv.GetPropertyText("sub-color")?.EndsWith("FFFF00", StringComparison.OrdinalIgnoreCase) == true, "The captions do not have the profile's look: " + Mpv.GetPropertyText("sub-color"));
            foreach (var name in off.Rects.Keys) Require(on.Rects[name] == off.Rects[name], $"{name} moved from {off.Rects[name]} to {on.Rects[name]}.");
            await Task.Delay(300);
            await screen.ShowControls();
            await screen.CaptureAsync("captions-hud-wide.png");
            Program.Log("PASS: captions are off at first; the button turns them on in the profile's look, and no control moves.");
        }

        /// <summary>The controls are away, and the captions have come down to the foot.</summary>
        private async Task<State> ControlsGone()
        {
            await screen.Until(state => !state.ControlsUp && LinesOf(state) is { Length: 2 } lines && lines[1].Y > state.HeadTop + 100, "The captions did not come down as the controls went.", 10);
            await Task.Delay(300);
            return await screen.Until(state => LinesOf(state).Length == 2, "The captions went with the controls.");
        }

        private async Task CaptionsAreTypedWithoutMoving()
        {
            await ControlsGone();
            var seen = new HashSet<string>();
            var places = new HashSet<(double, double)>();
            for (var watched = Stopwatch.StartNew(); watched.Elapsed < TimeSpan.FromSeconds(8); await Task.Delay(20))
                foreach (var line in LinesOf(await screen.QueryAsync()))
                {
                    seen.Add(line.Text);
                    places.Add((line.X, line.Y));
                }
            // Two rows, one place each: a row is typed where it stands, and moves up by one.
            Require(places.Count == 2 && places.Select(place => place.Item1).Distinct().Count() == 1, "The captions were in other places: " + string.Join(", ", places));
            Require(seen.Contains("THE FERRY IS LATE AGAIN.") && seen.Contains("FORTY MINUTES, THEY SAY.") && seen.Count > 8, "Not all was drawn as it was typed: " + string.Join(" | ", seen));
            await screen.CaptureAsync("captions-rolling.png");
            Program.Log($"PASS: rolling captions are drawn as they are typed ({seen.Count} texts) in two places, one under the other.");
        }

        private async Task CaptionsStandClearOfTheControls()
        {
            var low = LinesOf(await ControlsGone())[1].Y;
            await screen.ShowControls();
            var up = await screen.Until(state => LinesOf(state) is { Length: 2 } lines && lines[1].Y < state.HeadTop, "The controls stand over the captions.");
            Require(up.HeadTop - LinesOf(up)[1].Y < 120, "The captions went higher than the controls reach.");
            Require(Math.Abs(LinesOf(await ControlsGone())[1].Y - low) < 1, "The captions did not go back to where they were.");

            window.AppWindow.ResizeClient(new(620, 480));
            await screen.Until(state => state.Width < 700, "The video did not follow the window.");
            await Task.Delay(400);
            await screen.ShowControls();
            await screen.Until(state => LinesOf(state) is { Length: 2 } lines && lines[1].Y < state.HeadTop && lines[0].Y > 60, "The captions do not fit over the controls of a narrow window.");
            await screen.CaptureAsync("captions-hud-narrow.png");
            await screen.Until(state => !state.ControlsUp && LinesOf(state) is { Length: 2 } lines && lines[1].Y > 420, "The captions did not come down in a narrow window.", 10);
            await Task.Delay(150);
            await screen.CaptureAsync("captions-narrow.png");
            window.AppWindow.ResizeClient(new(1440, 900));
            await screen.Until(state => state.Width > 1200, "The video did not follow the window back.");
            Program.Log("PASS: captions stand over the controls while those are up, and at the foot otherwise, in a wide and a narrow window.");
        }

        private async Task TheKeyTurnsCaptionsOffAndOn()
        {
            Press(KeyC);
            await screen.Until(state => state.Captions == "", "C did not turn the captions off.");
            for (var repeat = 0; repeat < 3; repeat++)
                SendMessageW(screen.Video.Hwnd, 0x0100, new(KeyC), new(1 << 30));
            await Task.Delay(2500);
            Require((await screen.QueryAsync()).Captions == "", "The captions came back by themselves.");
            Press(KeyC);
            await screen.Until(state => LinesOf(state).Length == 2, "C did not turn the captions on.");
            Program.Log("PASS: the C key turns them off and on.");
        }

        private async Task CaptionsGoOnAfterASkip()
        {
            var session = server.Latest;
            await MovesAsync(() => { Press(Left); return Task.CompletedTask; }, Position - 10);
            await OneAfterAnother("after a skip");
            Press(End);
            await screen.Until(state => state.AtLive, "End did not go to live.");
            await OneAfterAnother("back at live");
            Require(server.Latest == session && session.MasterReads == 1, "The stream was loaded anew.");
            Program.Log("PASS: captions go on after a skip back and at live.");
        }

        /// <summary>The screens of the source follow each other: none stays from before.</summary>
        private async Task OneAfterAnother(string when)
        {
            string[] said = [">> GOOD EVENING, AND WELCOME.", "THE FERRY IS LATE AGAIN.", ">> HOW LATE IS IT?", "FORTY MINUTES, THEY SAY."];
            var whole = new List<int>();
            for (var watched = Stopwatch.StartNew(); watched.Elapsed < TimeSpan.FromSeconds(9); await Task.Delay(40))
            {
                var lines = LinesOf(await screen.QueryAsync());
                Require(lines.Length <= 2, $"Captions of before are drawn {when}: " + string.Join(" | ", lines.Select(line => line.Text)));
                if (lines.Length > 0 && Array.IndexOf(said, lines[^1].Text) is >= 0 and var line && (whole.Count == 0 || whole[^1] != line)) whole.Add(line);
            }
            Require(whole.Count >= 3 && whole.Zip(whole.Skip(1)).All(pair => pair.Second == (pair.First + 1) % 4), $"The captions do not follow each other {when}: " + string.Join(", ", whole));
        }

        private async Task TheChoiceGoesFromChannelToChannel()
        {
            Press(PageUp);
            await Watching("b");
            var without = await screen.ShowControls();
            Require(without.Captions == "" && !without.Rects.ContainsKey(CaptionsButton), "A channel without captions has a button for them.");

            Press(PageUp);
            await Watching("c");
            var state = await screen.Until(state => LinesOf(state).Length == 3, "The captions were not on in the next channel that has some.");
            var lines = LinesOf(state);
            Require(lines[0].Text == ">> Is it far?" && lines[1].X == lines[2].X && lines[1].X > lines[0].X + 50, "The second speaker's lines are not set in: " + state.Captions);
            await screen.ShowControls();
            await screen.CaptureAsync("captions-hud-speakers.png");
            // One block in the middle, once a whole screen has followed another.
            await screen.Until(state => !state.ControlsUp && LinesOf(state) is { Length: 3 } lines && lines[2].Y > 800 && lines[0].X > 250, "The captions did not come down, or are not in the middle.", 12);
            await Task.Delay(150);
            await screen.CaptureAsync("captions-speakers.png");
            Program.Log("PASS: the choice stays over a channel without captions, and each row keeps where it starts.");
        }

        private async Task CaptionsFoundLaterAreDrawn()
        {
            Press(PageUp);
            await Watching("d");
            var before = await screen.ShowControls();
            Require(!before.Rects.ContainsKey(CaptionsButton) && before.Captions == "", "Captions the server has not found are offered.");
            server["d"].CaptionServices = ["CC1"];
            var found = await screen.Until(state => LinesOf(state).Length == 2, "Captions that were found later are not drawn.");
            Require(LinesOf(found)[0].Y < 200, "Captions at the top of the picture did not stay there.");
            await screen.Until(state => !state.ControlsUp, "The controls did not go.", 10);
            var after = await screen.ShowControls();
            Require(after.Rects.ContainsKey(CaptionsButton), "The button did not come with the controls.");
            await screen.CaptureAsync("captions-top.png");
            Program.Log("PASS: captions the server finds later are drawn at once, at the top of the picture where they were put, and the button comes with the controls.");
        }

        private async Task NothingOfCaptionsOutlivesTheChannel()
        {
            await service.CloseAsync();
            await screen.Until(state => !state.On && state.Captions == "", "The captions outlived the channel.");
            await Until(() => Mpv.GetPropertyText("sub-visibility") == "yes" && Mpv.GetPropertyText("sid") is null or "no" && Mpv.GetPropertyText("sub-create-cc-track") == "no",
                $"A channel's subtitle options reach the next title: {Mpv.GetPropertyText("sub-visibility")}, {Mpv.GetPropertyText("sid")}.");
            await OpenAsync("a");
            Require((await screen.ShowControls()).Captions == "", "The choice outlived the viewer's time with channels.");
            await service.CloseAsync();
            Program.Log("PASS: leaving puts mpv's subtitles back as they were, and the next time captions are off.");
        }
    }
}
