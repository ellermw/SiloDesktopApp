using System.Collections.Concurrent;
using CommunityToolkit.Mvvm.Messaging;
using Microsoft.Extensions.DependencyInjection;
using SiloPlayer.Core.Localization;
using SiloPlayer.Messaging;
using SiloPlayer.Services;

/// <summary>
/// A channel made from the library, in the same shell, player service and libmpv as the rest of the live
/// player's test: its programs are files, made in code, that the library's player plays from where the
/// channel is.
/// </summary>
internal static partial class LiveTvPlaybackNativeFixture
{
    private const int KeyL = 0x4C;

    internal static async Task RunScheduledAsync()
    {
        var now = DateTimeOffset.UtcNow;
        using var server = new LiveTvPlaybackServer(
        [
            new("a", "Harbour One", "5.1", "blue", 210) { Program = "The Lighthouse", CaptionServices = ["CC1"], Captions = () => LiveTvCaptions.Standing([(15, 0, "HARBOUR")]) },
            new("m", "Movie Night", "5.5", "purple", 280) { Schedule = [new("one", 41, "The Long Crossing", now.AddSeconds(-40), now.AddHours(1)), new("later", 42, "Harbour Lights", now.AddHours(1), now.AddHours(2))] },
            new("b", "Garden", "6", "green", 100) { Program = "The Kitchen Garden", CaptionServices = ["CC1"], Captions = () => LiveTvCaptions.Standing([(15, 0, "GARDEN")]) },
            new("x", "Late Show", "7", "blue", 210) { Schedule = [new("queued", 43, "Night Train", now, now.AddHours(1))] },
        ], await LogoAsync())
        {
            Lists = new() { OnAir = channel => new(channel.Schedule?.FirstOrDefault()?.Title ?? channel.Program) },
        };
        server.AddFilm(41, 300, 30);
        server.AddFilm(42, 24, 160);
        server.AddFilm(43, 120, 330);
        server.AddFilm(1041, 296, 90);
        server.SingleVersionFile = 42;
        await WatchAsync(server, viewer => viewer.RunScheduledAsync(), AddTray);
    }

    private sealed partial class Viewer
    {
        private readonly List<string> _progress = [];

        internal async Task RunScheduledAsync()
        {
            WeakReferenceMessenger.Default.Register<PlaybackProgressUpdated>(this, (_, message) => _progress.Add(message.ContentId));
            try
            {
                await StepsAsync(AProgramIsJoinedWhereItsChannelIs, TheControlsAreTheLibrarysAndTheChannels, NothingGoesPastTheChannel, APauseFallsBehindAndLiveComesBack,
                    TheNextProgramFollowsOverTheLastPicture, AFileShorterThanItsSlotSaysSo, TheEdgeFollowsTheOwnedVersion,
                    AnIncompatiblePlanReleasesItsSlotBeforeThePinnedStart, AVanishedAlternateFallsBackToTheScheduledFile,
                    AStartThatFailsIsTriedAgainAndARefusedOneWaits, BothKindsOfChannelFollowEachOther,
                    TheCloakedListSuspendsProgramCounters, TheListOpensDuringAProgram, TheLastProgramGetsItsTurn, ExitDuringPreparationDoesNotPublishProgress, ExitLeavesNothingBehind);
            }
            finally { WeakReferenceMessenger.Default.UnregisterAll(this); }
        }

        private List<LiveTvPlaybackServer.Showing> Schedule => server["m"].Schedule!;
        /// <summary>Seconds into the file on air where the channel is.</summary>
        private double Channel
        {
            get
            {
                var now = DateTimeOffset.UtcNow;
                lock (Schedule) return (now - Schedule.Last(showing => showing.From <= now).From).TotalSeconds;
            }
        }

        /// <summary>The schedule from now on, which the channel is told of.</summary>
        private void Show(params LiveTvPlaybackServer.Showing[] showings)
        {
            lock (Schedule)
            {
                Schedule.Clear();
                Schedule.AddRange(showings);
            }
            service.LiveChannelForTests()?.GuideChanged(null);
        }

        private async Task<State> ProgramPlays(string title, double seconds = 14)
        {
            var state = await screen.Until(state => state.Scheduled && !state.Cover && state.Alpha <= 0 && state.Program.StartsWith(title, StringComparison.Ordinal), $"{title} did not play.", seconds);
            var at = Position;
            await Until(() => Position > at + 0.1, $"The picture of {title} does not move.");
            return state;
        }

        private async Task AProgramIsJoinedWhereItsChannelIs()
        {
            await provider.GetRequiredService<SiloPlayer.Core.Services.Tv.ILiveChannelPlayer>().OpenAsync(new("m", auth.SelectedProfileId));
            var cover = await screen.Until(state => state.Cover && state.Name == "Movie Night" && state.Program.Length > 0, "The cover did not come up with its channel.");
            var state = await ProgramPlays("The Long Crossing");
            await Until(() => Math.Abs(Channel - Position) < 6, $"The film was not joined where the channel is: {Position:0.0} of {Channel:0.0}.");
            foreach (var name in new[] { "btn_exit", "live_card", "btn_live_star", "btn_live_up", "btn_live_down" })
                Require(cover.Rects[name] == state.Rects[name], $"{name} moved from {cover.Rects[name]} to {state.Rects[name]} as the picture came.");
            var start = server.PlayStarts.Single();
            Require(start.GetProperty("origin").GetString() == "tv" && start.GetProperty("progress_persistence").GetString() == "client" && start.GetProperty("file_id").GetString() == "41"
                && start.GetProperty("allow_alternate_versions").GetBoolean() && Math.Abs(start.GetProperty("start_position").GetDouble() - Channel) < 12, "The start does not say what it should: " + start);
            Require(server.Started.IsEmpty && service.IsLiveTv && service.State == PlayerState.Expanded && service.Title == "Movie Night", "The channel was opened as something else.");
            Require(state.AtLive, "A channel that was just joined is behind.");
            Require(!(bool)Call(service, "IsPrematureEnd", 7195d, 7200d, false)! && (bool)Call(service, "IsPrematureEnd", 7189d, 7200d, false)!,
                "A scheduled ending did not use the channel's ten-second tolerance.");
            Program.Log($"PASS: a scheduled channel's film is joined {Channel - Position:0.0} s behind the channel, under its cover, with a start that says it is a channel's; Exit and the card stay where they were.");
        }

        private async Task TheControlsAreTheLibrarysAndTheChannels()
        {
            // The rail is complete once the file's tracks and chapters have been told.
            await screen.Until(state => state.Rects.ContainsKey("btn_quality") && state.Rects.ContainsKey("btn_chapters"), "The library's rail did not come.");
            var state = await screen.ShowControls();
            foreach (var name in new[] { "btn_play", "btn_skip_back", "btn_skip_fwd", "btn_cc", "btn_more", "btn_volume", "btn_fullscreen", "btn_live", "live_head" })
                Require(name == "live_head" || state.Rects.ContainsKey(name), $"There is no {name}.");
            Require(state.Rects["btn_minimize"].X < 0 && !state.Rects.ContainsKey("btn_next_ep") && !state.Rects.ContainsKey("btn_prev_ep"), "Something only a title of the library has is there.");
            await Task.Delay(300);
            await screen.CaptureAsync("scheduled-hud-wide.png");
            // The file says that it is all intro: nothing is skipped or offered for a channel.
            Require(service.ActiveIntro == null && service.Versions.Count == 1 && service.DesiredVideoPlaybackRate == 1 && !service.HasNextEpisodeForCurrentPlayback, "A marker, a version or a next title is left.");
            await MenuAsync("btn_quality", "quality", rows => Require(rows.Length >= 2 && rows.All(row => row.Id != "speed" && row.Section != "Source file"), "The settings offer a speed or a version: " + string.Join(", ", rows)));
            await MenuAsync("btn_more", "more", rows => Require(rows.Any(row => row.Id == "stats") && rows.All(row => row.Id is not ("pip" or "report")), "More offers what a channel has not: " + string.Join(", ", rows)));
            await MenuAsync("btn_cc", "subtitles", rows => Require(rows.Length == 1, "The subtitles are not the file's."), text => Require(!text.Contains("Add Subtitles", StringComparison.Ordinal) && text.Contains("Appearance", StringComparison.Ordinal), "The subtitle menu changes the library's file: " + text));
            foreach (var (width, height, name) in new[] { (900, 600, "middle"), (620, 480, "narrow") })
            {
                window.AppWindow.ResizeClient(new(width, height));
                await screen.Until(state => state.Width < width + 60, "The video did not follow the window.");
                await Task.Delay(400);
                await screen.ShowControls();
                await screen.CaptureAsync($"scheduled-hud-{name}.png");
            }
            window.AppWindow.ResizeClient(new(1440, 900));
            await screen.Until(state => state.Width > 1200, "The video did not follow the window back.");
            Press(NKey);
            await DockedAsync();
            await PictureRuns();
            Invoke(Back);
            await ExpandedAsync("The scheduled program did not return from the dock.");
            Program.Log("PASS: a program has the library's controls with the channel's head, card and way to live around them, hides the library minimize button, and docks and returns with the channel's shortcut.");
        }

        private async Task NothingGoesPastTheChannel()
        {
            var state = await screen.ShowControls();
            await PressSeekAsync(state, 250);
            await Until(() => !Seeking && Math.Abs(Position - Channel) < 7, $"A press past the channel went to {Position:0.0} of {Channel:0.0}.");
            Press(Right);
            await Task.Delay(700);
            Require(Position <= Channel + 0.5, $"A skip went past the channel: {Position:0.0} of {Channel:0.0}.");
            await Watch(0.5);
            Press(Left);
            state = await screen.Until(state => !state.AtLive, "A skip back did not leave live.");
            await Watch(0.5);
            state = await screen.ShowControls();
            await Task.Delay(300);
            await screen.CaptureAsync("scheduled-behind.png");
            await ClickAsync("btn_live");
            await screen.Until(state => state.AtLive, "Go to live did not.");
            await Until(() => !Seeking && Math.Abs(Position - Channel) < 6, $"Go to live went to {Position:0.0} of {Channel:0.0}.");
            await Watch(0.5);
            Require(server.PlayStarts.Count == 1, "A move started the file anew.");
            Program.Log("PASS: a press beyond the channel and a skip forward stop where it is, a skip back leaves live, and the pill comes back.");
        }

        private async Task APauseFallsBehindAndLiveComesBack()
        {
            Press(Space);
            await Until(() => Mpv.IsPaused && service.IsPaused, "Space did not pause the program.");
            var at = Position;
            await screen.Until(state => !state.AtLive, "A paused program does not fall behind its channel.", 14);
            var edge = (await screen.ShowControls()).Edge;
            await screen.Until(state => state.Edge >= edge + 2, "The channel does not move on along the bar while the picture stands.");
            Require(Math.Abs(Position - at) < 0.1, "The paused picture moved.");
            await screen.CaptureAsync("scheduled-paused.png");
            Press(KeyL);
            await Until(() => !Mpv.IsPaused && !Seeking && Math.Abs(Position - Channel) < 6, "L did not go on at live.");
            await screen.Until(state => state.AtLive, "The way to live is still offered at live.");
            await Watch(1);
            Program.Log("PASS: the channel moves on along the bar under a paused picture, and L goes on where it is.");
        }

        private async Task TheNextProgramFollowsOverTheLastPicture()
        {
            var starts = server.PlayStarts.Count;
            var first = Schedule[0];
            var end = DateTimeOffset.UtcNow.AddSeconds(7);
            var watchReads = server.Count("GET", "/api/v2/watch/film-42");
            // A slot half a minute longer than its file.
            Show(first with { To = end }, new("two", 42, "Harbour Lights", end, end.AddSeconds(34)), new("three", 43, "Night Train", end.AddSeconds(34), end.AddHours(1)));
            await Until(() => server.Count("GET", "/api/v2/watch/film-42") == watchReads + 1, "The next watch detail was not read ahead.");
            Require(server.PlayStarts.Count == starts && (await screen.QueryAsync()).Scheduled, "Reading ahead disturbed the program already on.");
            await using var film = screen.Film();
            await screen.Until(state => state.Cover && state.Program.StartsWith("Harbour Lights", StringComparison.Ordinal), "The next program's cover did not come.");
            await screen.CaptureAsync("scheduled-between.png");
            await ProgramPlays("Harbour Lights");
            await Task.Delay(300);
            var frames = await film.StopAsync();
            var dark = frames.Count(frame => frame.Light < 20);
            Require(dark == 0, $"{dark} of {frames.Count} frames were dark between the programs, down to {frames.Min(frame => frame.Light):0}.");
            Require(server.PlayStarts.Count == starts + 1 && server.PlayStarts.Last().GetProperty("file_id").GetString() == "42", "The next program was not started once.");
            Require(!server.PlayStarts.Last().GetProperty("allow_alternate_versions").GetBoolean(), "A single version was not pinned at the boundary.");
            Require(server.Count("GET", "/api/v2/watch/film-42") == watchReads + 1, "The single version's watch detail was read again at the boundary.");
            Require(!server.Overlapped && server.Playing == 1, "The next program was started before the one before it was stopped.");
            Require(Math.Abs(Channel - Position) < 6 || Position < 6, $"The next program was not joined at its start: {Position:0.0}.");
            Program.Log($"PASS: at the end of the slot the next program follows over the last picture, without a dark frame in {frames.Count}, once the server has the stream back.");
        }

        private async Task AFileShorterThanItsSlotSaysSo()
        {
            var state = await screen.Until(state => state.Cover && state.Title.Length > 0, "The end of the file was not said.", 40);
            state = await screen.Until(next => next.Cover && next.CoverNext == "Night Train (1987)", "The gap did not name the next program.");
            Require(!state.Detail.Contains("next program starts soon", StringComparison.Ordinal) && !state.Retry,
                "The named program kept the generic wait hint or an action to retry.");
            Require(server.Playing == 0, "The program that is over was not stopped.");
            await Task.Delay(400);
            await screen.CaptureAsync("scheduled-gap.png");
            await ProgramPlays("Night Train", 24);
            Program.Log("PASS: a file that ends before its slot names the next program on the cover, and that program starts by itself.");
        }

        private async Task TheEdgeFollowsTheOwnedVersion()
        {
            var now = DateTimeOffset.UtcNow;
            server.UseAlternateForNextStart = 1041;
            Show(new LiveTvPlaybackServer.Showing("alternate", 41, "The Shorter Crossing", now.AddSeconds(-30), now.AddSeconds(270)));
            await ProgramPlays("The Shorter Crossing");
            await screen.ShowControls();
            var state = await screen.Until(current => current.AtLive && Math.Abs(Channel - current.Edge - 4) < 1.5,
                "The seek limit did not follow the accepted version's timeline.");
            Require(service.Versions.Single().FileId == 1041 && Math.Abs(state.Edge - Position) < 6,
                "The app kept the scheduled file's inventory or it disagreed with the live edge.");
            await screen.CaptureAsync("scheduled-alternate.png");
            Program.Log("PASS: the server's shorter version plays to the slot's end and the live edge and source inventory follow its file.");
        }

        private async Task AnIncompatiblePlanReleasesItsSlotBeforeThePinnedStart()
        {
            var before = server.PlayStarts.Count;
            var now = DateTimeOffset.UtcNow;
            // The scheduled 296s copy has a compatible 300s sibling, but the planner sends a 120s cut.
            server.UseAlternateForNextStart = 43;
            Show(new LiveTvPlaybackServer.Showing("wrong-cut", 1041, "The Original Crossing", now.AddSeconds(-30), now.AddSeconds(266)));
            await ProgramPlays("The Original Crossing");
            var starts = server.PlayStarts.Skip(before).ToArray();
            Require(starts.Length == 2 && starts[0].GetProperty("file_id").GetString() == "41"
                && starts[0].GetProperty("allow_alternate_versions").GetBoolean()
                && starts[1].GetProperty("file_id").GetString() == "1041"
                && !starts[1].GetProperty("allow_alternate_versions").GetBoolean(),
                "The incompatible plan did not fall back once to the pinned scheduled file.");
            Require(!server.Overlapped && server.Playing == 1 && service.Versions.Single().FileId == 1041,
                "The incompatible session was not released before the scheduled file played.");
        }

        private async Task AVanishedAlternateFallsBackToTheScheduledFile()
        {
            var before = server.PlayStarts.Count;
            var now = DateTimeOffset.UtcNow;
            server.RefusePlay = () => server.PlayStarts.Last().GetProperty("file_id").GetString() == "41"
                ? ("source_unavailable", false) : null;
            try
            {
                Show(new LiveTvPlaybackServer.Showing("vanished", 1041, "The Scheduled Crossing", now.AddSeconds(-30), now.AddSeconds(266)));
                service.LiveChannelForTests()!.SetShown(false);
                service.LiveChannelForTests()!.SetShown(true);
                await ProgramPlays("The Scheduled Crossing");
                var starts = server.PlayStarts.Skip(before).ToArray();
                Require(starts.Length == 2 && starts[0].GetProperty("file_id").GetString() == "41"
                    && starts[1].GetProperty("file_id").GetString() == "1041"
                    && !starts[1].GetProperty("allow_alternate_versions").GetBoolean() && service.Versions.Single().FileId == 1041,
                    "The unavailable alternate did not fall back once to the pinned scheduled file.");
            }
            finally { server.RefusePlay = null; }
        }

        private async Task AStartThatFailsIsTriedAgainAndARefusedOneWaits()
        {
            var refusals = 0;
            server.RefusePlay = () => Interlocked.Increment(ref refusals) == 1 ? ("dependency_unavailable", true) : null;
            var now = DateTimeOffset.UtcNow;
            ChangeSubtitleDelay(100);
            Show(new LiveTvPlaybackServer.Showing("four", 41, "The Long Crossing", now.AddSeconds(-20), now.AddHours(1)));
            service.LiveChannelForTests()!.SetShown(false);
            service.LiveChannelForTests()!.SetShown(true);
            var state = await screen.Until(state => state.Cover && state.Title.Length > 0, "A start that failed was not said.");
            Require(state.Detail.Contains("Trying again", StringComparison.Ordinal), "The failure says something else: " + state.Detail);
            Require(server.SubtitleOffsetMs == 100, "Rollover discarded the subtitle offset.");
            await ProgramPlays("The Long Crossing");

            server.RefusePlay = () => ("no_compatible_route", false);
            now = DateTimeOffset.UtcNow;
            Show(new LiveTvPlaybackServer.Showing("five", 43, "Night Train", now.AddSeconds(-10), now.AddHours(1)));
            service.LiveChannelForTests()!.SetShown(false);
            service.LiveChannelForTests()!.SetShown(true);
            state = await screen.Until(state => state.Cover && state.Title.Length > 0 && state.Detail.Contains("next program", StringComparison.Ordinal), "A refused start was not said.");
            await Task.Delay(500);
            Require(state.CoverReason.Length != 0, "A refused file did not explain why it was refused.");
            await screen.CaptureAsync("scheduled-refused.png");
            window.AppWindow.ResizeClient(new(620, 580));
            await screen.Until(state => state.Width < 700 && state.CoverReason.Length > 0, "The refused cover did not resize.");
            await screen.ShowControls();
            await screen.CaptureAsync("scheduled-refused-narrow.png");
            window.AppWindow.ResizeClient(new(1440, 900));
            await screen.Until(state => state.Width > 1200, "The refused cover did not return to full size.");
            var starts = server.PlayStarts.Count;
            await Task.Delay(6500);
            Require(server.PlayStarts.Count == starts, "A refused program was tried again.");
            server.RefusePlay = null;
            now = DateTimeOffset.UtcNow;
            Show(new LiveTvPlaybackServer.Showing("six", 41, "The Long Crossing", now.AddSeconds(-60), now.AddHours(1)));
            await ProgramPlays("The Long Crossing");
            Program.Log("PASS: a start that failed in passing is tried again by itself; a refused one is not, and the next program plays.");
        }

        private void ChangeSubtitleDelay(int milliseconds)
        {
            Require(service.SubtitlePreferencesLoaded, "Subtitle preferences did not load.");
            _ = service.SetSubtitleOffsetAsync(milliseconds);
            Require(service.SubtitleOffsetMs == milliseconds, "The subtitle offset was not applied.");
        }

        private async Task BothKindsOfChannelFollowEachOther()
        {
            server.SingleStream = true;
            server.BeforeReply = call => call.Method == "DELETE" && call.Path.StartsWith("/api/v2/playback/", StringComparison.Ordinal)
                ? Task.Delay(750) : Task.CompletedTask;
            try
            {
                ChangeSubtitleDelay(200);
                Press(PageUp);
                await Watching("b");
            }
            finally { server.BeforeReply = null; }
            Require(server.SubtitleOffsetMs == 200, "Switching channels discarded the subtitle offset.");
            Require(!(await screen.QueryAsync()).Scheduled && server.Playing == 0, "The program outlived its channel.");
            await screen.ShowControls();
            await screen.CaptureAsync("scheduled-then-live.png");
            server.SubtitleLook = new { fontColor = "#ffff00" };
            Press(KeyC);
            await screen.Until(state => state.Captions != "" && Mpv.GetPropertyText("sub-color")?.EndsWith("FFFF00", StringComparison.OrdinalIgnoreCase) == true,
                "Live captions did not load the original profile appearance.");
            Press(PageDown);
            await ProgramPlays("The Long Crossing");
            Require(server.Latest.EndReason == "stopped", "The live session was left to run out.");
            // The profile now holds the appearance saved while the scheduled program was playing.
            server.SubtitleLook = new { fontColor = "#00ffff" };
            Press(PageDown);
            await Watching("a");
            await screen.Until(state => state.Captions != "" && Mpv.GetPropertyText("sub-color")?.EndsWith("00FFFF", StringComparison.OrdinalIgnoreCase) == true,
                "Live captions restored the appearance from before the program.");
            Press(KeyC);
            Press(PageUp);
            await ProgramPlays("The Long Crossing");
            Require(!server.Overlapped, "One kind of channel was started before the other was stopped.");
            Program.Log("PASS: channel up and down go through both kinds, and each gives its stream back before the other starts.");
        }

        private async Task TheCloakedListSuspendsProgramCounters()
        {
            await ProgramPlays("The Long Crossing");
            var channel = service.LiveChannelForTests()!;
            void Rows(string reason, int dropped) => Call(service, "AnnouncePlaybackInfoRows", reason,
                $$$"""[{"header":"VIDEO","rows":[{"id":"video.droppedFrames","label":"Dropped frames","value":"{{{dropped}}}"}]}]""");
            Rows("open", 0);
            try
            {
                Rows("update", 1);
                var panel = Get(service, "_playbackInfoAnnouncements")!;
                Require(Get(panel, "_pending") != null, "No scheduled counter was pending.");
                // Stay on this dispatcher turn: Show has activated the tray but Reveal hasn't run.
                channel.ToggleList();
                Require(Tray != null && !Revealed, "The list was not cloaked.");
                Call(panel, "Flush"); // A deadline already dispatched before activation.
                Rows("update", 2);
                var spoken = (Dictionary<string, string>)Get(panel, "_spoken")!;
                Require(spoken["video.droppedFrames"] == "0" && Get(panel, "_pending") == null, "The cloaked list admitted counter speech.");
                channel.CloseList();
                Rows("update", 3);
                Require(Get(panel, "_pending") != null, "Dismissal before Reveal left speech suspended.");
            }
            finally
            {
                channel.CloseList();
                Call(service, "AnnouncePlaybackInfoRows", "close", "");
            }
        }

        private async Task TheListOpensDuringAProgram()
        {
            await ProgramPlays("The Long Crossing");
            Press(KeyI);
            await PanelOpen();
            await OpenListAsync();
            await PanelClosed("The list did not hide program statistics.");
            await StandsBesideThePicture();

            var locales = LocaleService.Shared;
            var original = locales.Current.Resolution;
            var reports = new ConcurrentQueue<string[]>();
            void Observe(string[] message)
            {
                if (message is ["silo-stats-panel-rows", _, _]) reports.Enqueue(message);
            }
            Mpv.ScriptMessageReceived += Observe;
            try
            {
                Press(0x1B);
                await Gone("Escape did not close the list over the program.");
                Require((await PanelOpen()).Scheduled && service.LiveChannelForTests()?.ChannelId == "m", "Escape left the program.");
                await Until(() => !reports.IsEmpty, "Dismissal did not restore program statistics.");
                var queued = reports.First();
                Require(queued[1] == "update", "Dismissal did not resume the open panel.");

                // Replay the restored rows on the reset's dispatcher turn, before translated rows can arrive.
                locales.Apply(locales.Create(AppLocaleResolution.Resolve("de", ["de"], "de-DE")));
                Call(service, "AnnouncePlaybackInfoRows", queued[1], queued[2]);
                Require(Get(service, "_playbackInfoAnnouncements") == null, "The old language established the spoken baseline.");
                await Until(() => Get(service, "_playbackInfoAnnouncements") != null, "Translated program statistics were not announced.");

                Press(0x36); // Garden, channel 6.
                await Until(() => Revealed, "A digit did not open the list over the program.");
                await PanelClosed();
                reports.Clear();
                locales.Apply(locales.Create(original));
                Require(Get(service, "_playbackInfoAnnouncements") == null, "The language change did not reset speech while browsing.");
                Activate();
                await Until(() => !Model.Busy && FocusedRow() == "b", "The list did not focus channel 6.");
                await KeyAsync(Windows.System.VirtualKey.Enter, () => Tray == null, "Picking channel 6 did not close the list.");
                await Watching("b");
                await Gone("The list stayed over the picked channel.");
                Require(reports.TryPeek(out var first) && first[1] == "close", "Picking a channel restored the outgoing program's statistics.");
            }
            finally
            {
                Mpv.ScriptMessageReceived -= Observe;
                if (locales.Current.Resolution != original) locales.Apply(locales.Create(original));
            }
            Press(PageDown);
            await ProgramPlays("The Long Crossing");
        }

        private async Task TheLastProgramGetsItsTurn()
        {
            var live = service.LiveChannelForTests()!;
            var queued = server["x"].Schedule!;
            lock (queued) queued[0] = queued[0] with { From = DateTimeOffset.UtcNow };
            var gate = (SemaphoreSlim)Get(service, "_authoritySwitchGate")!;
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var starts = server.PlayStarts.Count;
            // Keep the authority gate busy as it would be during cleanup of an accepted start.
            Require(await gate.WaitAsync(TimeSpan.FromSeconds(5)), "The playback gate was busy before the switch.");
            server.BeforeReply = call => call.Method == "DELETE" && call.Path.StartsWith("/api/v2/playback/", StringComparison.Ordinal)
                ? release.Task : Task.CompletedTask;
            try
            {
                live.Pick("x");
                await Until(() => Get(service, "_viewerPlayReservation") != null, "The intermediate program never queued.");
                live.Pick("m");
                await Until(() => Get(service, "_tvProgram") != null, "The last program was not prepared.");
                release.SetResult();
                await Until(() => server.Playing == 0, "The held DELETE did not settle.");
                Require(server.PlayStarts.Count == starts, "A queued program bypassed the busy gate.");
            }
            finally
            {
                release.TrySetResult();
                server.BeforeReply = null;
                gate.Release();
            }
            await ProgramPlays("The Long Crossing");
            Require(server.PlayStarts.Count == starts + 1 && server.PlayStarts.Last().GetProperty("file_id").GetString() == "41",
                "A canceled reservation displaced the final program.");
        }

        private async Task ExitDuringPreparationDoesNotPublishProgress()
        {
            var requested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var answered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            server.BeforeReply = call =>
            {
                if (call is not { Method: "POST", Path: "/api/v2/playback/start" }) return Task.CompletedTask;
                requested.TrySetResult();
                return release.Task;
            };
            // Do not allocate a new stream after the caller has canceled its request.
            server.RefusePlay = () => { answered.TrySetResult(); return ("dependency_unavailable", true); };
            try
            {
                service.LiveChannelForTests()!.Pick("x");
                await requested.Task.WaitAsync(TimeSpan.FromSeconds(10));
                Require(service.ContentId == "film-43" && Mpv.Position > 0, "The new title did not have an old picture's sample.");
                var closing = service.CloseAsync();
                release.SetResult();
                await closing;
                await answered.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Require(_progress.Count == 0, "Exit during preparation published another picture's progress.");
            }
            finally
            {
                release.TrySetResult();
                server.BeforeReply = null;
                server.RefusePlay = null;
            }
            await provider.GetRequiredService<SiloPlayer.Core.Services.Tv.ILiveChannelPlayer>().OpenAsync(new("m", auth.SelectedProfileId));
            await ProgramPlays("The Long Crossing");
        }

        private async Task ExitLeavesNothingBehind()
        {
            await screen.ShowControls();
            ChangeSubtitleDelay(300);
            await ClickAsync("btn_exit");
            await Until(() => service.State == PlayerState.Idle && !service.IsLiveTv, "Exit did not leave the channel.");
            await Until(() => server.Playing == 0, "Exit did not stop the program.");
            Require(server.SubtitleOffsetMs == 300, "Exit discarded the subtitle offset.");
            Require((bool)Call(service, "IsPrematureEnd", 7195d, 7200d, false)!, "A library title inherited the channel's EOF tolerance.");
            var state = await screen.QueryAsync();
            Require(!state.On && !state.Scheduled, "The channel's controls outlived it.");
            var calls = server.Calls.Count;
            await Task.Delay(2500);
            var after = server.Calls.Skip(calls).Where(call => call.Path.Contains("/tv/", StringComparison.Ordinal) || call.Path.Contains("/playback", StringComparison.Ordinal)).ToArray();
            Require(after.Length == 0, "The channel is still being asked for: " + string.Join(", ", after.Select(call => call.ToString())));
            Require(_progress.Count == 0, "A channel's program was told to the library as progress: " + string.Join(", ", _progress));
            var saved = server.Calls.Where(call => call.Method != "GET" && (call.Path.Contains("/progress", StringComparison.Ordinal) && !call.Path.StartsWith("/api/v2/playback/", StringComparison.Ordinal)
                || call.Path.Contains("-prefs", StringComparison.Ordinal) || call.Path.Contains("/watched", StringComparison.Ordinal))).ToArray();
            Require(saved.Length == 0, "Something was saved for the title: " + string.Join(", ", saved.Select(call => call.ToString())));
            Require(server.PlayStarts.All(start => start.GetProperty("origin").GetString() == "tv" && start.GetProperty("progress_persistence").GetString() == "client"), "A start did not say that it is a channel's.");
            Program.Log($"PASS: Exit stops the program and asks for nothing more; {server.PlayStarts.Count} starts all said they were a channel's, and no progress, watched state or track choice was kept.");
        }

        /// <summary>Opens one of the library's menus from its button, looks at what it offers and closes it.</summary>
        private async Task MenuAsync(string button, string name, Action<(string Id, string Section)[]> check, Action<string>? words = null)
        {
            await screen.ShowControls();
            await ClickAsync(button);
            object? menu = null;
            await Until(() => (menu = Get(service, "_nativeMenu")) != null, $"The {name} menu did not open.");
            static string Of(object row, string property) => (string)row.GetType().GetProperty(property, Private | System.Reflection.BindingFlags.Public)!.GetValue(row)!;
            check([.. ((System.Collections.IEnumerable)Get(menu!, "_choices")!).Cast<object>().Select(row => (Of(row, "Id"), Of(row, "Section")))]);
            var root = (Microsoft.UI.Xaml.FrameworkElement)Get(menu!, "_root")!;
            await Until(() => root.IsLoaded, $"The {name} menu has nothing in it.");
            await Task.Delay(200);
            words?.Invoke(string.Join(" / ", Descendants(root).OfType<Microsoft.UI.Xaml.Controls.TextBlock>().Select(text => text.Text)));
            if (ReferenceEquals(menu, Get(service, "_nativeMenu")))
            {
                await CaptureAsync(root, $"scheduled-menu-{name}.png");
                Call(menu!, "Input", "cancel");
            }
            await Until(() => Get(service, "_nativeMenu") == null, $"The {name} menu did not close.");
            await Task.Delay(200);
        }

        /// <summary>A press on the library's own bar, at this second of the file.</summary>
        private async Task PressSeekAsync(State state, double seconds)
        {
            var x = state.Seek.From + (state.Seek.To - state.Seek.From) * seconds / state.Length;
            Mouse(0x0200, x, (int)state.Seek.Y);
            Mouse(0x0201, x, (int)state.Seek.Y);
            await Task.Delay(60);
            Mouse(0x0202, x, (int)state.Seek.Y);
        }
    }
}
