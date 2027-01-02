using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Models.Playback;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.WatchCompanion;
using SiloPlayer.Player;
using SiloPlayer.Services;
using Windows.Graphics;
using Windows.Graphics.Imaging;

/// <summary>
/// The Watch Companion over a real libmpv window: the on-screen button, start chip and way back drawn by the shipped OSC, and the
/// app's own panel and pause card windows, fed by a scripted server and a synthetic clip. Everything stays off screen, and the
/// pictures put the windows over the video at their real places.
/// </summary>
internal static class WatchCompanionNativeFixture
{
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.DeclaredOnly;
    private const int PlayingFile = 48213;

    internal static async Task RunAsync(Window owner)
    {
        var services = typeof(SiloPlayer.App).GetField("_services", BindingFlags.NonPublic | BindingFlags.Static)!;
        var previousServices = services.GetValue(null);
        var locale = LocaleService.Shared.Current;
        using var foreground = new ForegroundProbe(WinRT.Interop.WindowNative.GetWindowHandle(owner));
        var server = new Server();
        using var wire = new Wire();
        using var http = new HttpClient(wire);
        var api = new SiloApiClient(http); api.SetBaseUrl("https://companion.fixture.invalid"); api.SetProfile("synthetic");
        var settings = new SettingsService(Path.Combine(Program.ResultDirectory, "companion-settings"));
        var capabilities = new WatchCompanionCapabilityCache(server);
        using var provider = new ServiceCollection().AddSingleton(settings).AddSingleton(api).AddSingleton(http)
            .AddSingleton<IWatchCompanionApi>(server).AddSingleton(capabilities)
            .AddSingleton(new AccessibilityService(settings, new ThemeService(settings, new SettingsApi(api)))).BuildServiceProvider();
        services.SetValue(null, provider);
        using var auth = new AuthService(api, new AuthApi(api));
        var playback = new PlaybackApi(api); var catalog = new CatalogApi(api);
        var service = new PlayerService(playback, catalog, auth, api, settings, new SettingsApi(api));
        var manager = new PlaybackManager(playback, catalog, auth, api);
        manager.UseWatchDetail(new()
        {
            ContentId = "episode:s02e06", Type = "episode", Title = "Low Tide", SeriesTitle = "The Lantern Coast", SeasonNumber = 2, EpisodeNumber = 6,
            Versions = [new()
            {
                FileId = PlayingFile, Duration = 1500, AudioTracks = [new AudioTrackInfo { Title = "English" }],
                Chapters = [new() { Index = 0, Title = "Harbour", StartSeconds = 0, EndSeconds = 700 }, new() { Index = 1, Title = "The vote", StartSeconds = 700, EndSeconds = 1500 }],
            }],
        });
        await manager.StartSessionAsync(PlayingFile);
        if (owner.AppWindow.Presenter is OverlappedPresenter presenter) presenter.SetBorderAndTitleBar(false, false);
        owner.AppWindow.MoveAndResize(new RectInt32(-20000, -20000, 1440, 810));
        var video = new MpvVideoWindow();
        var mpv = new MpvPlayer();
        var stage = new Stage(owner, service, video, mpv, server, settings);
        try
        {
            video.Create(WinRT.Interop.WindowNative.GetWindowHandle(owner)); video.Show();
            mpv.InitializeWithWindow(video.Hwnd); video.SetMpv(mpv);
            mpv.SetProperty("ao", "null"); mpv.SetProperty("loop-file", "inf"); mpv.SetProperty("hr-seek", "yes");
            Set(service, "_mpv", mpv); Set(service, "_playbackManager", manager); Set(service, "_videoWindow", video);
            Set(service, "_activeTransportPlan", new PlaybackTransportPlan(PlaybackSemanticMethod.Direct, PlaybackTransportKind.DirectProgressive, false));
            Property(service, "State", PlayerState.Expanded); Property(service, "ContentId", "episode:s02e06");
            Property(service, "Versions", manager.WatchDetail!.Versions);
            Call(service, "WireMpvEvents");
            await stage.LoadAsync(manager);

            // Each part starts from the same player, so one that fails leaves the others their own say.
            var failures = new List<string>();
            foreach (var (name, run) in new (string, Func<Task>)[]
            {
                ("start", () => StartAsync(stage)), ("landings", () => SeekLandingsAsync(stage)), ("tabs", () => PanelAsync(stage, capabilities)),
                ("pause", () => PauseAsync(stage)), ("arrival", () => ArrivalAsync(stage)), ("ask", () => AskAsync(stage)),
                ("party", () => PartyAndReturnAsync(stage)), ("sizes", () => SizesAsync(stage)), ("language", () => LanguageAndTextSizeAsync(stage, locale)),
                ("foreground", () =>
                {
                    foreground.Complete();
                    return Task.CompletedTask;
                }),
                ("sources", () => SourcesAsync(stage)),
                // Real key messages need the thread's own focus, so they come after the foreground check.
                ("keyboard", () => KeyboardAsync(stage, locale)),
                ("ownership", () => OwnershipAsync(stage, manager, auth)),
            })
            {
                try { await run(); }
                catch (Exception ex)
                {
                    var error = ex is TargetInvocationException { InnerException: { } inner } ? inner : ex;
                    Program.Log($"FAIL: watch-companion {name}: {error}");
                    failures.Add($"{name}: {error.Message}");
                    await stage.TryPicture("failure-" + name);
                    LocaleService.Shared.Apply(LocaleService.Shared.Create(locale.Resolution));
                    await stage.ResetAsync(capabilities);
                }
            }
            Require(failures.Count == 0, string.Join(" | ", failures));
        }
        finally
        {
            LocaleService.Shared.Apply(LocaleService.Shared.Create(locale.Resolution));
            Call(service, "DisposeCompanion");
            Call(service, "RetireNativeMenus");
            Call(service, "StopPlaybackStallWatchdog");
            stage.Dispose();
            Set(service, "_videoWindow", null); Set(service, "_mpv", null); Set(service, "_playbackManager", null);
            manager.Dispose(); service.Dispose();
            services.SetValue(null, previousServices);
            video.Dispose(); mpv.Dispose();
            await Task.Delay(40);
        }
    }

    // -- The start of an episode: the chip, the button and the panel it opens --

    private static async Task StartAsync(Stage stage)
    {
        await stage.SizeAsync(1440, 810);
        await stage.PlayAtAsync(30);
        await Until(() => stage.View.Chip != null, "The start chip was not offered in the first three minutes.");
        var chip = await stage.PartAsync("btn_chip");
        var button = await stage.PartAsync("btn_companion");
        Require(chip.W > 100 && chip.H == 44 && button.W == 44, $"The chip or the button was not laid out: {chip}, {button}.");
        await stage.Picture("01-chip-1440", panel: false);
        Require(!stage.Panel.Shown && !stage.Card.Shown, "Something opened by itself.");

        await stage.PressAsync(chip);
        await Until(() => stage.Panel.Shown && stage.View.ActiveTab == CompanionTab.Previously, "The start chip did not open Previously on.");
        Require(!stage.Mpv.IsPaused, "Opening the panel paused the video.");
        await Until(() => stage.Panel.Named("Mara found the letter") != null, "The recap did not show.");
        await stage.Settle();
        stage.CheckSidePanel("start");
        Invoke(stage.Panel.Named("Mara found the letter")!);
        await Until(() => stage.Panel.Text("Subtitle line") != null, "A bullet did not open to its subtitle line.");
        await stage.Picture("02-previously-1440");

        // The video keeps its clicks while the panel is open.
        await stage.PressAsync(new(300, 400, 2, 2));
        await Until(() => stage.Mpv.IsPaused, "A click on the video did not pause it while the panel was open.");
        Require(stage.Panel.Shown, "A click on the video closed the panel.");
        await Task.Delay(900);
        await stage.PressAsync(new(300, 400, 2, 2));
        await Until(() => !stage.Mpv.IsPaused, "A second click did not play the video on.");
        Require(stage.Panel.Shown && !stage.Card.Shown, "The panel closed, or a card came up, for a short pause.");
        await stage.PressAsync(await stage.PartAsync("btn_companion"));
        await Until(() => !stage.Panel.Shown, "The button did not close the panel.");
        Program.Log("PASS: the chip opens Previously on without a pause, a bullet opens to its line, and the video keeps its clicks.");
    }

    private static async Task SeekLandingsAsync(Stage stage)
    {
        var player = stage.Mpv;
        var latest = new TaskCompletionSource<double?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var obsolete = new TaskCompletionSource<double?>(TaskCreationOptions.RunContinuationsAsynchronously);
        // Submit both from the event pump: even if the first seek finishes immediately its events
        // are still queued when the second is installed. Only the second command can claim a frame.
        void Scrub()
        {
            player.PlaybackRestarted -= Scrub;
            player.SeekTracked(180, true, at => obsolete.TrySetResult(at));
            player.SeekTracked(603, true, at => latest.TrySetResult(at));
        }
        player.PlaybackRestarted += Scrub;
        try
        {
            player.Seek(90);
            var at = await latest.Task.WaitAsync(TimeSpan.FromSeconds(8));
            Require(!obsolete.Task.IsCompleted && at is >= 600 and <= 606, $"A queued seek claimed the wrong frame: {at}.");
        }
        finally { player.PlaybackRestarted -= Scrub; }
        await stage.SeekAsync(180);
        var output = Get(stage.Service, "_nativeOutputOwner")!;
        await Until(() => Get(output, "CompanionLanding") == null, "The viewer seek did not confirm its decoded frame.");

        // Queue the automatic skip on the same event turn, before the fractional scrub can land.
        void ScrubIntoMarker()
        {
            player.PlaybackRestarted -= ScrubIntoMarker;
            stage.Service.RequestUserSeek(200.1234, forceResume: true);
            Call(stage.Service, "RequestSeek", 240d, false, PlaybackStartTrigger.Automatic, null);
        }
        player.PlaybackRestarted += ScrubIntoMarker;
        try
        {
            player.Seek(90);
            await Until(() => stage.Service.UserSeekPosition >= 242 && Get(output, "CompanionLanding") == null,
                "Playback did not advance past the automatic skip.");
            Require(Get(stage.Session, "EffectivePosition") is double position && position >= 241,
                "Watch Companion stayed at the scrub target after the automatic skip.");
        }
        finally { player.PlaybackRestarted -= ScrubIntoMarker; }
    }

    // -- The tabs: places equal from the first moment to the loaded one --

    private static async Task PanelAsync(Stage stage, WatchCompanionCapabilityCache capabilities)
    {
        var server = stage.Server;
        await stage.SeekAsync(754);
        var held = server.HeldLines = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await stage.OpenAsync(CompanionTab.JustSaid);
        await Until(() => stage.Panel.Text("Reading subtitles…") != null, "Just said showed nothing while the lines were read.");
        await stage.Settle();
        var waiting = stage.Panel.Places("Just said", "Before ");
        await stage.Picture("03-justsaid-waiting-1440");
        held.SetResult(); server.HeldLines = null;
        await Until(() => stage.Panel.Text("Nobody leaves the harbour tonight") != null, "The last lines did not show.");
        await stage.Settle();
        Same(waiting, stage.Panel.Places("Just said", "Before "), "Just said");
        await stage.Picture("04-justsaid-1440");
        var start = stage.View.JustSaid!.At - 21;
        var line = stage.Panel.Named("Nobody leaves the harbour tonight")!;
        var from = line.TransformToVisual(stage.Panel.Root).TransformPoint(default);
        Invoke(line);
        await Until(() => Math.Abs(stage.Mpv.Position - start) <= 1.5, $"A line did not replay from a second before it ({stage.Mpv.Position:0.##}).");
        Require(Get(stage.Service, "_companionReplayLine") is double heldLine && heldLine == start + 1, "Just said did not protect the dialogue after its lead-in.");
        Require(ReferenceEquals(line, stage.Panel.Named("Nobody leaves the harbour tonight")) && line.TransformToVisual(stage.Panel.Root).TransformPoint(default) == from,
            "The list was drawn again or moved by a replay.");

        // Previously on: a recap being written, then the same place with its rows, and a translation with its switch.
        server.Sections = _ => Server.Make(Server.State("preparing"));
        stage.Session.Reload();
        await stage.TabAsync("Previously on");
        await Until(() => stage.Panel.Text("Getting earlier episodes ready…") != null, "A recap being written said nothing.");
        await stage.Settle();
        waiting = stage.Panel.Places("Previously on");
        await stage.Picture("05-previously-waiting-1440");
        server.Sections = request => Server.Make(Server.Translated(Server.Previously(), request.Original), earlier: true);
        stage.Session.Reload();
        await Until(() => stage.Panel.Text("Translated from French") != null, "A translated recap did not say so.");
        await stage.Settle();
        Same(waiting, stage.Panel.Places("Previously on"), "Previously on");
        await stage.Picture("06-previously-translated-1440");
        Invoke(stage.Panel.Named("Earlier episodes")!);
        await Until(() => stage.Panel.Text("The lighthouse keeper vanished") != null, "The earlier episodes did not show.");
        await stage.Settle();
        await stage.Picture("07-earlier-1440");
        Invoke(stage.Panel.ButtonWith("Back to recap")!);
        await Until(() => stage.Panel.Text("Translated from French") != null, "Back to recap did not return.");

        // A season's first episode: the closed group shows nothing of last season, and the opened one its rows.
        server.Sections = request => Server.Make(Server.State("empty", "nothing_earlier"), Server.LastSeason(request.OpenLastSeason));
        stage.Session.Reload();
        await Until(() => stage.Panel.Named("Season 1, Last 3 episodes") != null, "Last season's group did not show.");
        Require(stage.Panel.Text("The ship left port") == null, "The closed group showed last season's text.");
        await stage.Settle();
        await stage.Picture("08-lastseason-closed-1440");
        Invoke(stage.Panel.Named("Season 1, Last 3 episodes")!);
        await Until(() => stage.Panel.Named("The ship left port") != null, "Last season's group did not open.");
        Invoke(stage.Panel.Named("The ship left port")!);
        await stage.Settle();
        await stage.Picture("09-lastseason-open-1440");
        stage.CheckSidePanel("last season");

        // A server with the lines alone: one tab and no rail.
        server.Capability = new() { State = "available", Allowed = true, JustSaid = true };
        capabilities.Invalidate();
        stage.Session.SetEnabled(false); stage.Session.SetEnabled(true);
        await Until(() => stage.View.Tabs == CompanionTabs.JustSaid && stage.Panel.Text("Select a line to replay.") != null, "Just said alone did not show.");
        await stage.Settle();
        Require(!stage.Panel.Buttons.Any(button => Shows(button) && AutomationProperties.GetName(button) == "Ask"), "One tab alone still showed a rail.");
        await stage.Picture("10-justsaid-alone-1440");
        server.Capability = Server.Everything(); capabilities.Invalidate();
        stage.Session.SetEnabled(false); stage.Session.SetEnabled(true);
        server.Sections = Server.Ready;
        stage.Session.Reload();
        await Until(() => stage.View.Tabs.Has(CompanionTab.Ask) && stage.View.Tabs.Has(CompanionTab.Previously), "The recap tabs did not come back.");
        stage.Session.Close();
        await Until(() => !stage.Panel.Shown, "The panel did not close.");
        Program.Log("PASS: every tab keeps its title, scope, rail and frame from waiting to loaded, replays keep the list, and one tab alone has no rail.");
    }

    // -- A sustained pause: the card, its place while the recap is written, and So far --

    private static async Task PauseAsync(Stage stage)
    {
        var server = stage.Server;
        await stage.PlayAtAsync(754);
        server.Sections = request => Server.Make(Server.Previously(), soFar: request.AtSeconds == null ? null : Server.State("preparing"));
        stage.Session.Reload();
        stage.Service.SetPaused(true);
        await Until(() => stage.Card.Shown && stage.Card.Text("So far") != null, "The card did not come up for a sustained pause.");
        await stage.Settle();
        var outline = stage.Card.Outline;
        var first = stage.Card.Buttons.Where(button => Shows(button)).Select(button => stage.Card.Place(button)).ToArray();
        Require(outline.Width > 300 && outline.Height > 150 && first.Length == 4, $"The card's outline or rows are wrong: {outline}, {first.Length} buttons.");
        await stage.Picture("11-card-writing-1440");
        server.Sections = request => Server.Make(Server.Previously(), soFar: request.AtSeconds == null ? null : Server.SoFar("preparing", 750));
        await Until(() => stage.Card.Text("Mara reaches the lighthouse") != null, "The written events did not reach the card.");
        await stage.Settle();
        var second = stage.Card.Buttons.Where(button => Shows(button)).Select(button => stage.Card.Place(button)).ToArray();
        Require(stage.Card.Outline.Equals(outline) && first.Zip(second).All(pair => Near(pair.First, pair.Second)),
            $"The card moved when its words arrived: {string.Join(" ", first)} -> {string.Join(" ", second)}.");
        // The words that took a bar's place fade in, and stay.
        await Until(() => stage.Card.Text("Mara reaches the lighthouse")!.Opacity == 1, "The words that arrived on the card did not fade in.");
        await stage.Picture("12-card-ready-1440");

        Invoke(stage.Card.Buttons.First(button => AutomationProperties.GetName(button).StartsWith("So far", StringComparison.Ordinal)));
        await Until(() => stage.Panel.Shown && stage.View.ActiveTab == CompanionTab.SoFar && !stage.Card.Shown, "The card's row did not open So far in its place.");
        await Until(() => stage.Panel.Text("Writing up to 12:30…") != null, "Events of an earlier point did not say that the new one is being written.");
        await stage.Settle();
        await stage.Picture("13-sofar-1440");
        Require(stage.Mpv.IsPaused, "Opening the panel from the card played the video.");
        Invoke(stage.Panel.Named("Jump to 4:10")!);
        await Until(() => Math.Abs(stage.Mpv.Position - 250) <= 1, $"An event did not jump to its line ({stage.Mpv.Position:0.##}).");
        Require(stage.Mpv.IsPaused, "A jump played a paused video.");
        Require(Get(stage.Service, "_companionReplayLine") is 250d, "So far did not protect the selected line.");
        stage.Session.Close();
        await Until(() => stage.Card.Shown, "The card did not come back while the same pause goes on.");
        Invoke(stage.Card.Buttons.First(button => AutomationProperties.GetName(button) == "Close"));
        await Until(() => !stage.Card.Shown, "The card's own Close did not close it.");
        stage.Service.SetPaused(false);
        await Until(() => !stage.Mpv.IsPaused, "Playback did not go on.");
        await stage.PlayAtAsync(754);
        stage.Service.SetPaused(true);
        await Until(() => stage.Card.Shown, "The card of the next pause did not come up.");
        await Until(() => stage.Card.Outline.Height > 150, "The next card had no outline of its own.");
        stage.Service.SetPaused(false);
        await Until(() => !stage.Card.Shown, "The card stayed after the pause.");
        Program.Log("PASS: the pause card keeps its outline and rows while So far is written, opens the panel, and closes for its own pause alone.");
    }

    // -- The wait for a recap and its arrival, with Windows animations on and off (official #7246) --

    private static async Task ArrivalAsync(Stage stage)
    {
        var motion = typeof(SiloPlayer.App).Assembly.GetType("SiloPlayer.Helpers.SystemMotion", true)!;
        const BindingFlags hidden = BindingFlags.Static | BindingFlags.NonPublic;
        Require((bool)motion.GetField("s_followsChanges", hidden)!.GetValue(null)!, "The animation setting cannot be set for the check.");
        var setting = motion.GetField("s_animationsEnabled", hidden)!;
        var saved = setting.GetValue(null);
        var server = stage.Server;
        try
        {
            var at = 882;
            foreach (var animations in new[] { true, false })
            {
                setting.SetValue(null, animations);
                var tag = animations ? "motion" : "still";

                // Previously on: three placeholder rows, then the recap's rows in their place.
                await stage.PlayAtAsync(at);
                stage.Session.Close();
                await Until(() => !stage.Panel.Shown, "The panel did not close.");
                server.Sections = _ => Server.Make(Server.State("preparing"));
                stage.Session.Reload();
                await stage.OpenAsync(CompanionTab.Previously);
                await Until(() => Recap(stage) is { } shown && Flag(shown, "Waiting") && Amount(shown, "WaitOpacity") > .99, "The wait did not show in the panel.");
                await stage.Settle();
                var recap = Recap(stage)!;
                var bars = Bars(recap);
                Require(bars.Count == 9 && bars.All(bar => Math.Abs(bar.ActualHeight - 10) < .5), $"The panel's placeholder rows are wrong: {bars.Count} bars.");
                Require(await PulsesAsync(bars[0]) == animations, animations ? "The panel's bars do not pulse." : "The panel's bars pulse with animations off.");
                var waiting = stage.Panel.Places("Previously on");
                await stage.Picture($"50-previously-waiting-{tag}");

                server.Sections = _ => Server.Make(Server.Previously(), earlier: true);
                stage.Session.Reload();
                IReadOnlyList<UIElement> Bulleted() => ((Panel)VisualTreeHelper.GetChild(recap, 1)).Children.ToList();
                await ArriveAsync(recap, Bulleted, 4, animations, animations ? "51-previously-arriving.png" : null);
                await stage.Settle();
                Same(waiting, stage.Panel.Places("Previously on"), "Previously on " + tag);
                await stage.Picture($"52-previously-arrived-{tag}");

                // The same text read again plays nothing again, and neither does opening on a recap that is ready.
                stage.Session.Reload();
                await StaysAsync(recap, Bulleted, "The same text arrived again.");
                stage.Session.Close();
                await Until(() => !stage.Panel.Shown, "The panel did not close.");
                await stage.OpenAsync(CompanionTab.Previously);
                await StaysAsync(recap, Bulleted, "A recap that was ready moved as the panel opened.");

                // So far: the wait for a point, the events of an earlier one standing in, and the point's own.
                server.Sections = request => Server.Make(Server.Previously(), soFar: request.AtSeconds == null ? null : Server.State("preparing"));
                stage.Session.Reload();
                await stage.TabAsync("So far");
                stage.Service.SetPaused(true);
                await Until(() => Recap(stage) is { } shown && Flag(shown, "Waiting") && Amount(shown, "WaitOpacity") > .99
                    && stage.Panel.Text("Writing recap…") != null, "So far being written did not show its wait.");
                await stage.Settle();
                var soFar = Recap(stage)!;
                await stage.Picture($"53-sofar-waiting-{tag}");
                IReadOnlyList<UIElement> Events() => ((Panel)((Panel)VisualTreeHelper.GetChild(soFar, 1)).Children[0]).Children.ToList();
                server.Sections = request => Server.Make(Server.Previously(), soFar: request.AtSeconds == null ? null : Server.SoFar("preparing", 630));
                stage.Session.Reload();
                await ArriveAsync(soFar, Events, 3, animations, null);
                await Until(() => stage.Panel.Text("Writing up to") != null, "Events of an earlier point did not say that the new one is being written.");
                await stage.Settle();
                await stage.Picture($"54-sofar-standin-{tag}");
                var footer = stage.Panel.Text("Select a moment")!;
                server.Sections = request => Server.Make(Server.Previously(), soFar: request.AtSeconds == null ? null : Server.SoFar("ready", 620));
                stage.Session.Reload();
                await ArriveAsync(soFar, Events, 3, animations, null);
                await Until(() => stage.Panel.Text("Writing up to") == null, "The finished point kept the line of the earlier one.");
                Require(ReferenceEquals(footer, stage.Panel.Text("Select a moment")), "The foot was drawn again for a later point.");
                stage.Service.SetPaused(false);
                stage.Session.Close();
                await Until(() => !stage.Panel.Shown, "The panel did not close.");
                at += 60;
            }
            // A window that goes while a recap is still being written leaves nothing running behind it.
            setting.SetValue(null, true);
            await stage.PlayAtAsync(at);
            server.Sections = _ => Server.Make(Server.State("preparing"), Server.State("preparing"), earlier: true);
            stage.Session.Reload();
            await stage.OpenAsync(CompanionTab.Previously);
            stage.Session.SetLastSeasonOpen(true);
            await Until(() => stage.Panel.Text("Writing last season") != null, "Last season did not start waiting.");
            var main = Recap(stage)!;
            var group = Descendants<FrameworkElement>(stage.Panel.Root).Single(element => element.GetType().Name == "RecapArrival"
                && !ReferenceEquals(element, main) && Shows(element));
            static bool Runs(object part) => Get(Get(part, "_frames")!, "Running") is true;
            static bool Both(FrameworkElement arrival, bool running) => Runs(arrival) == running && Runs(Read(arrival, "Status")) == running;
            await Until(() => Both(main, true) && Both(group, true), "Both recaps should be moving.");
            stage.Session.ShowEarlier();
            await Until(() => Both(main, false) && Both(group, false), "Hidden recaps still move on Earlier episodes.");
            stage.Session.BackToRecap();
            await Until(() => Both(main, true) && Both(group, true), "Returning to the recap did not resume the wait.");
            server.Sections = _ => Server.Make(Server.State("preparing"));
            stage.Session.Reload();
            await Until(() => Both(main, true) && Both(group, false), "A removed last-season group still moves.");
            stage.Session.SetLastSeasonOpen(false);

            // Deliver both answers on one UI turn, before a leaving frame can finish.
            server.Sections = _ => Server.Make(Server.Previously());
            stage.Session.Reload();
            Call(stage.Service, "ShowCompanionView");
            Require(Read(main, "Phase").ToString() == "Leaving", "The waiting rows did not begin leaving.");
            server.Sections = _ => Server.Make(Server.State("failed"));
            stage.Session.Reload();
            Call(stage.Service, "ShowCompanionView");
            await Task.Delay(850);
            Require(stage.Panel.Text(WatchCompanionText.RecapFailed) != null && Both(main, false), "The arrival cleared a newer failure.");

            server.Sections = _ => Server.Make(Server.State("preparing"));
            stage.Session.Reload();
            await Until(() => Both(main, true), "The recap did not start waiting before native close.");
            ((Window)Get(Get(stage.Service, "_companionPanel")!, "_window")!).Close();
            await Until(() => !stage.View.Open && Both(main, false), "The natively closed window still draws waiting rows.");
            await stage.OpenAsync(CompanionTab.Previously);
            await Until(() => Recap(stage) is { } shown && Flag(shown, "Waiting"), "The wait did not show before the window went.");
            var left = Recap(stage)!;
            var frames = Get(left, "_frames")!;
            await Until(() => Get(frames, "Running") is true, "The waiting rows do not move.");
            Call(stage.Service, "RetireCompanionWindows");
            Require(Get(frames, "Running") is false && !Flag(left, "Waiting"), "A closed panel still draws its waiting rows.");
            stage.Session.Close();

            server.Sections = Server.Ready;
            stage.Session.Reload();
            Program.Log("PASS: the panel holds a recap's place while it is written, its rows arrive one by one (and swap with animations off), "
                + "nothing above them moves, and the same text is not replayed.");
        }
        finally { setting.SetValue(null, saved); }
    }

    private static FrameworkElement? Recap(Stage stage) => stage.Panel.Shown
        ? Descendants<FrameworkElement>(stage.Panel.Root).FirstOrDefault(element => element.GetType().Name == "RecapArrival" && Shows(element)) : null;

    private static List<Border> Bars(FrameworkElement arrival) => Descendants<Border>(VisualTreeHelper.GetChild(arrival, 0))
        .Where(bar => Math.Abs(bar.ActualHeight - 10) < .5 && bar.Child == null && Shows(bar)).ToList();

    private static async Task<bool> PulsesAsync(Border bar)
    {
        var first = bar.Opacity;
        for (var sample = 0; sample < 20; sample++)
        {
            await Task.Delay(45);
            if (Math.Abs(bar.Opacity - first) > .02) return true;
        }
        return false;
    }

    private static object Read(FrameworkElement arrival, string name) => arrival.GetType().GetProperty(name, Any)!.GetValue(arrival)!;
    private static bool Flag(FrameworkElement arrival, string name) => (bool)Read(arrival, name);
    private static double Amount(FrameworkElement arrival, string name) => (double)Read(arrival, name);

    // Watches one change: through the official stages with animations on, straight there with them off.
    private static async Task ArriveAsync(FrameworkElement arrival, Func<IReadOnlyList<UIElement>> rows, int count, bool animations, string? picture)
    {
        var stages = new HashSet<string>();
        var partial = false;
        var version = rows().Count;
        var changed = false;
        var watch = Stopwatch.StartNew();
        while (watch.Elapsed < TimeSpan.FromSeconds(12))
        {
            stages.Add(Read(arrival, "Phase").ToString()!);
            var shown = rows();
            changed |= Flag(arrival, "Moving");
            partial |= shown.Any(row => row.Opacity is > 0 and < .999);
            if (picture != null && shown.Count > 0 && shown[0].Opacity is > .2 and < .9)
            {
                await MediaParityNativeFixture.CaptureAsync(arrival, picture);
                picture = null;
            }
            var done = Read(arrival, "Phase").ToString() == "Still" && !Flag(arrival, "Moving") && !Flag(arrival, "Waiting") && shown.Count >= count;
            if (done && (!animations || changed)) break;
            await Task.Delay(8);
        }
        Require(rows().Count >= count, "The recap did not arrive.");
        if (animations) Require(changed && partial && stages.Count > 1, "The recap cut in: " + string.Join(',', stages) + " partial=" + partial);
        else Require(stages.SetEquals(["Still"]) && !partial && !changed, "The recap moved with animations off: " + string.Join(',', stages));
        Require(rows().All(row => row.Opacity == 1 && row.RenderTransform is null or MatrixTransform && row.IsHitTestVisible) && arrival.Clip == null,
            "A row was left out of place.");
    }

    private static async Task StaysAsync(FrameworkElement arrival, Func<IReadOnlyList<UIElement>> rows, string message)
    {
        for (var sample = 0; sample < 12; sample++)
        {
            Require(Read(arrival, "Phase").ToString() == "Still" && !Flag(arrival, "Moving") && !Flag(arrival, "Waiting")
                && rows().All(row => row.Opacity == 1), message);
            await Task.Delay(30);
        }
    }

    // -- Ask --

    private static async Task AskAsync(Stage stage)
    {
        var server = stage.Server;
        server.Sections = Server.Ready;
        await stage.PlayAtAsync(754);
        stage.Service.SetPaused(true);
        await Until(() => stage.Mpv.IsPaused, "The clip did not pause.");
        await stage.OpenAsync(CompanionTab.Ask);
        await Until(() => stage.Panel.Text("Uses earlier episodes and this episode through") != null, "The empty Ask tab said nothing.");
        await stage.Settle();
        await stage.Picture("14-ask-empty-1440");
        var foot = stage.Panel.Place(stage.Panel.Box);
        Require(!stage.Session.View.Ask!.CanSend, "Send was offered without a question.");
        stage.Panel.Box.Text = "Who hid the letter in the lighthouse?";
        await Until(() => stage.View.Ask?.CanSend == true, "The typed question did not reach the session.");
        server.HeldAnswer = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Invoke(stage.Panel.Named("Send question")!);
        await Until(() => stage.Panel.Text("Finding an answer…") != null, "A question under way said nothing: " + stage.View.Ask?.Exchange?.Failure);
        await stage.Settle();
        await stage.Picture("15-ask-answering-1440");
        server.HeldAnswer.SetResult(); server.HeldAnswer = null;
        await Until(() => stage.Panel.Text("Sources") != null && stage.Panel.Box.Text == "", "The answer did not show, or the asked question stayed in the field.");
        await stage.Settle();
        Require(Near(foot, stage.Panel.Place(stage.Panel.Box)), "The question field moved when the answer came.");
        await stage.Picture("16-ask-answer-1440");
        Require(server.Questions.Count == 1 && server.Questions[0].AtSeconds < 758, "The question was sent more than once, or about a later moment.");

        Invoke(stage.Panel.Named("Replay from")!);
        await Until(() => stage.Panel.Text("replaying 11:40") != null && Math.Abs(stage.Mpv.Position - 698) <= 1, "Ask's replay did not say where it is.");
        await stage.Settle();
        await stage.Picture("18-ask-replaying-1440");
        Invoke(stage.Panel.ButtonWith("Back to 12:3")!);
        await Until(() => stage.Mpv.Position > 750 && stage.Panel.Text("replaying 11:40") == null, "Back to the asked moment did not return.");
        Require(stage.Panel.Text("Sources") != null, "Ask's own seeks forgot the answer.");

        server.AnswerError = new ApiException("rate_limited", "Slow down.", 429, retryAfterSeconds: 42);
        stage.Panel.Box.Text = "And who saw it?";
        await Until(() => stage.View.Ask?.CanSend == true, "A second question could not be sent.");
        Invoke(stage.Panel.Named("Send question")!);
        await Until(() => stage.Panel.Text("Try again in 42 seconds.") != null, "A rate limit did not say how long it lasts.");
        await stage.Settle();
        Require(stage.Panel.Box.Text == "And who saw it?", "A refused question left the field.");
        await stage.Picture("19-ask-limited-1440");
        server.AnswerError = null;
        Invoke(stage.Panel.Named("Send question")!);
        await Until(() => stage.Panel.Text("Sources") != null, "The question could not be sent again.");
        Program.Log("PASS: Ask keeps its field in place, asks once, replays a source, returns to the asked moment and keeps a refused question.");
    }

    /// <summary>Ask with an answer on screen: the one that is there, or a new one.</summary>
    private static async Task AnswerAsync(Stage stage)
    {
        await stage.OpenAsync(CompanionTab.Ask);
        await Until(() => stage.View.Ask != null && stage.Panel.Box.ActualWidth > 0, "Ask did not show.");
        if (stage.View.Ask!.Exchange?.Response == null)
        {
            stage.Panel.Box.Text = "Who hid the letter in the lighthouse?";
            await Until(() => stage.View.Ask?.CanSend == true, "The typed question did not reach the session.");
            Invoke(stage.Panel.Named(WatchCompanionText.AskSend)!);
        }
        await Until(() => stage.Panel.Text(WatchCompanionText.AskSources) != null, "The answer did not show.");
        await stage.Settle();
    }

    // A mark moves the focus to its source, which Windows counts as asking for the foreground while the fixture is in the background.
    private static async Task SourcesAsync(Stage stage)
    {
        await stage.PlayAtAsync(754);
        stage.Service.SetPaused(true);
        await Until(() => stage.Mpv.IsPaused, "The clip did not pause.");
        await AnswerAsync(stage);
        Invoke(stage.Panel.Named("Show source 2")!);
        await stage.Settle();
        var lit = stage.Panel.Named("Play S2 · E3")!;
        Require(stage.Panel.InView(lit) && AutomationProperties.GetItemStatus(lit).Length > 0, "A mark did not light its source and bring it into view.");
        await Until(() => stage.Panel.FocusedName.StartsWith("Play S2 · E3", StringComparison.Ordinal), "The focus did not follow the mark to its source.");
        await stage.Picture("40-ask-source-lit-1440");
        stage.Session.Close();
        Program.Log("PASS: a mark lights its source, brings it clear of the edges and moves the focus to it.");
    }

    // -- A Watch Party guest, and the way back from an earlier episode --

    private static async Task PartyAndReturnAsync(Stage stage)
    {
        var service = stage.Service;
        await AnswerAsync(stage);
        service.SetWatchTogetherOverlay(new() { RoomId = "room", Phase = "playing", PlaybackState = "playing", Code = "K4QT", MemberCount = 3, SelfRole = "guest", SelfCanSeek = false }, "connected");
        await Until(() => !stage.View.CanSeek && stage.View.InRoom, "The guest's room did not reach the companion.");
        await stage.Settle();
        await stage.Picture("20-ask-guest-1440");
        Require(stage.Panel.Named("Replay from") == null && stage.Panel.Named("Play S2") == null, "A guest could press a cited line.");
        await stage.TabAsync("Just said");
        await Until(() => stage.Panel.Text("Only the host can seek in a Watch Party.") != null, "A guest was not told who can seek.");
        await stage.Settle();
        await stage.Picture("21-justsaid-guest-1440");
        stage.Session.Close();
        await stage.Settle();
        await stage.Picture("22-party-card-back-1440", panel: false);
        service.SetWatchTogetherOverlay(null);
        await Until(() => stage.View.CanSeek && !stage.View.InRoom, "Leaving the room did not reach the companion.");

        // The start takes the jump it was asked for, and no other start does.
        var jumpType = typeof(PlayerService).GetNestedType("CompanionJump", BindingFlags.NonPublic)!;
        var jump = Activator.CreateInstance(jumpType, "episode:s02e06", PlayingFile, 251d, new WatchCompanionReturn("episode:s02e08", 50001, 1994), new CompanionPlace(2, 8, 1))!;
        Set(service, "_pendingCompanionJump", jump);
        Call(service, "BeginCompanionPlay", "episode:s02e06", 999);
        Require(Get(service, "_companionJump") == null, "A start of another file took the way back.");
        Set(service, "_pendingCompanionJump", jump);
        Call(service, "BeginCompanionPlay", "episode:s02e06", PlayingFile);
        Call(service, "QueueCompanionView");
        await stage.WaitPartAsync("back_pill", true);
        await stage.Settle();
        await stage.Picture("23-wayback-1440", panel: false);
        await stage.SizeAsync(560, 760);
        await stage.WaitPartAsync("back_pill", true);
        await stage.Picture("24-wayback-560", panel: false);
        await stage.SizeAsync(1440, 810);
        await stage.PressAsync(await stage.WaitPartAsync("btn_back_x", true));
        await stage.WaitPartAsync("back_pill", false);
        Require(Get(Get(service, "_companionJump")!, "Return") == null, "Dismissing the way back kept it.");
        Program.Log("PASS: a guest reads lines without pressing them, and the way back belongs to its own start and leaves when dismissed.");
    }

    // -- Other sizes --

    private static async Task SizesAsync(Stage stage)
    {
        await stage.SizeAsync(960, 600);
        await stage.OpenAsync(CompanionTab.Previously);
        await Until(() => stage.Panel.Named("Mara found the letter") != null, "The recap did not show at 960.");
        await stage.Settle();
        stage.CheckSidePanel("960");
        await stage.Picture("25-previously-960");
        await AnswerAsync(stage);
        await stage.Picture("26-ask-960");

        await stage.SizeAsync(800, 600);
        await stage.Settle();
        stage.CheckSidePanel("800");
        await stage.Picture("27-ask-800");

        await stage.SizeAsync(560, 760);
        await stage.Settle();
        var bounds = stage.Panel.Over(stage.Video.Hwnd, stage.Scale);
        Require(Near(bounds, new(0, 290, 560, 470)), $"The bottom sheet is in the wrong place: {bounds}.");
        await stage.Picture("28-ask-sheet-560");
        await stage.TabAsync("So far");
        await stage.Settle();
        await stage.Picture("29-sofar-sheet-560");

        await stage.SizeAsync(860, 420);
        await stage.Settle();
        bounds = stage.Panel.Over(stage.Video.Hwnd, stage.Scale);
        Require(Math.Abs(bounds.Width - 384) <= 1 && Math.Abs(bounds.X + bounds.Width - 860) <= 1 && bounds.Y == 0, $"The drawer is in the wrong place: {bounds}.");
        await stage.TabAsync("Just said");
        await stage.Settle();
        await stage.Picture("30-drawer-860x420");
        stage.Session.Close();
        await stage.PlayAtAsync(754);
        stage.Service.SetPaused(true);
        var pill = await stage.WaitPartAsync("btn_chip", true);
        Require(!stage.Card.Shown, "The card showed beside the one button of a short player.");
        await stage.Picture("31-short-pill-860x420", panel: false);
        await stage.PressAsync(pill);
        await Until(() => stage.Panel.Shown, "The one button of a short player opened nothing.");
        stage.Session.Close();
        await stage.SizeAsync(560, 760);
        await Until(() => stage.Card.Shown, "The narrow card did not show.");
        await stage.Settle();
        await stage.Picture("32-card-560");
        stage.Session.DismissCard();
        await stage.SizeAsync(1440, 810);
        Program.Log("PASS: side panel, bottom sheet, short drawer, one button and narrow card stand where the official player puts them.");
    }

    // -- Right to left, and the largest text --

    private static async Task LanguageAndTextSizeAsync(Stage stage, AppLocale locale)
    {
        Apply(stage, "ar");
        await stage.OpenAsync(CompanionTab.Previously);
        await Until(() => stage.Panel.Named("Mara found the letter") != null, "The recap did not show in Arabic.");
        await stage.Settle();
        Require(stage.Panel.Root.FlowDirection == FlowDirection.RightToLeft, "The panel was not mirrored.");
        stage.CheckSidePanel("Arabic");
        Invoke(stage.Panel.Named("Mara found the letter")!);
        await stage.Settle();
        await stage.Picture("33-previously-arabic-1440");
        await AnswerAsync(stage);
        await stage.Picture("34-ask-arabic-1440");
        stage.Session.Close();
        await stage.PlayAtAsync(754);
        stage.Service.SetPaused(true);
        await Until(() => stage.Card.Shown, "The card did not show in Arabic.");
        await stage.Settle();
        await stage.Picture("35-card-arabic-1440");
        stage.Session.DismissCard();
        LocaleService.Shared.Apply(LocaleService.Shared.Create(locale.Resolution));
        Call(stage.Service, "RefreshCompanionText");
        stage.Title();

        Apply(stage, "de");
        await stage.OpenAsync(CompanionTab.JustSaid);
        await Until(() => stage.View.JustSaid?.Body == JustSaidBody.Lines, "The lines did not show in German.");
        await stage.Settle();
        await stage.Picture("36-justsaid-german-1440");
        stage.Session.Close();
        LocaleService.Shared.Apply(LocaleService.Shared.Create(locale.Resolution));
        Call(stage.Service, "RefreshCompanionText");
        stage.Title();

        var saved = stage.Settings.Load(); saved.UiTextScale = "x-large"; stage.Settings.Save(saved);
        try
        {
            Call(stage.Service, "RetireCompanionWindows");
            await stage.OpenAsync(CompanionTab.Previously);
            await Until(() => stage.Panel.Named("Mara found the letter") != null, "The recap did not show at the largest text size.");
            await stage.Settle();
            await stage.Picture("37-previously-large-1440");
            await AnswerAsync(stage);
            await stage.Picture("38-ask-large-1440");
            stage.Session.Close();
            await stage.PlayAtAsync(760);
            stage.Service.SetPaused(true);
            await Until(() => stage.Card.Shown, "The card did not show at the largest text size.");
            await stage.Settle();
            await stage.Picture("39-card-large-1440");
            stage.Session.DismissCard();
        }
        finally
        {
            saved = stage.Settings.Load(); saved.UiTextScale = "default"; stage.Settings.Save(saved);
            Call(stage.Service, "RetireCompanionWindows");
        }
        Program.Log("PASS: the companion in Arabic, in German and at the largest text size.");
    }

    // -- Real key messages to the panel's own window --

    private static async Task KeyboardAsync(Stage stage, AppLocale locale)
    {
        stage.Service.SetPaused(false);
        await stage.OpenAsync(CompanionTab.Previously);
        await stage.Settle();
        await stage.FocusAsync("Previously on");
        await stage.KeyAsync(0x27, () => stage.View.ActiveTab == CompanionTab.SoFar && stage.Panel.FocusedName == "So far", "Right did not move to the next tab.");
        await stage.KeyAsync(0x23, () => stage.View.ActiveTab == CompanionTab.Ask && stage.Panel.FocusedName == "Ask", "End did not reach the last tab.");
        await stage.KeyAsync(0x24, () => stage.View.ActiveTab == CompanionTab.Previously, "Home did not reach the first tab.");
        await stage.KeyAsync(0x25, () => stage.View.ActiveTab == CompanionTab.Ask, "Left did not go round to the last tab.");

        // Letters typed in the field are the player's shortcuts anywhere else.
        var paused = stage.Mpv.IsPaused;
        await Until(() => stage.Panel.Box.Focus(FocusState.Programmatic), "The question field took no focus.");
        await Task.Delay(100);
        foreach (var letter in "km f") Require(PostMessageW(OwnFocus(), 0x0102, letter, 1), "Could not type into the owned field.");
        await Until(() => stage.Panel.Box.Text == "km f", "The field did not take the typed letters: " + stage.Panel.Box.Text);
        Require(stage.Mpv.IsPaused == paused && !stage.Mpv.GetMute() && stage.Service.State == PlayerState.Expanded && stage.Panel.Shown,
            "Typing in Ask reached the player.");
        await stage.KeyAsync(0x1B, () => !stage.Panel.Shown, "Escape in the panel did not close it.");
        await Until(async () => (await stage.QueryAsync("btn_companion")).Focus == "btn_companion", "Closing by key did not return the focus to the button.");

        // From the video: Escape closes the panel before it does anything else.
        await stage.OpenAsync(CompanionTab.JustSaid);
        stage.Mpv.SendKeypress("ESC");
        await Until(() => !stage.Panel.Shown, "Escape on the video did not close the panel.");
        Require(stage.Service.State == PlayerState.Expanded, "Escape left the player with the panel open.");

        // A mirrored rail: Left goes on.
        Apply(stage, "ar");
        await stage.OpenAsync(CompanionTab.Previously);
        await stage.Settle();
        await stage.FocusAsync(WatchCompanionText.Tab(CompanionTab.Previously));
        await stage.KeyAsync(0x25, () => stage.View.ActiveTab == CompanionTab.SoFar, "Left did not go on in a right-to-left rail.");
        LocaleService.Shared.Apply(LocaleService.Shared.Create(locale.Resolution));
        Call(stage.Service, "RefreshCompanionText");
        stage.Title();
        stage.Session.Close();
        Program.Log("PASS: keys move between the tabs, type in Ask without reaching the player, and close the panel with the focus back on its button.");
    }

    private static void Apply(Stage stage, string language)
    {
        LocaleService.Shared.Apply(LocaleService.Shared.Create(AppLocaleResolution.Resolve(language, [], language == "ar" ? "ar-SA" : language)));
        Call(stage.Service, "RefreshCompanionText");
        stage.Title();
    }

    private static async Task OwnershipAsync(Stage stage, PlaybackManager manager, AuthService auth)
    {
        await AnswerAsync(stage);
        var service = stage.Service;
        var session = manager.CurrentSession!;
        var terminal = typeof(PlayerService).GetNestedType("PlaybackTerminalState", BindingFlags.NonPublic)!;
        try
        {
            Property(manager, "CurrentSession", null!);
            Set(service, "_playbackTerminalState", Activator.CreateInstance(terminal, 100d, "test", false, true, session, false));
            Call(service, "SyncCompanion");
            Require(!stage.View.Available, "A terminal play with no session kept the companion visible.");
            Set(service, "_playbackTerminalState", null);
            Call(service, "SyncCompanion");
            Require(stage.View.Open, "A session gap forgot the panel.");
            Property(service, "State", PlayerState.Minimized);
            Call(service, "SyncCompanion");
            Require(!stage.View.Available, "Minimizing during a session gap kept the companion visible.");
        }
        finally
        {
            Set(service, "_playbackTerminalState", null);
            Property(manager, "CurrentSession", session);
            Property(service, "State", PlayerState.Expanded);
            Call(service, "SyncCompanion");
        }

        var ask = stage.Session.Ask;
        ask.SetDraft("Another private question");
        Require(stage.View.Ask?.Exchange?.Response != null, "No answer was present before switching profiles.");
        Property(service, "State", PlayerState.Minimized);
        Call(service, "SyncCompanion");
        auth.SelectProfile("another");
        Require(Get(ask, "Exchange") == null && Get(ask, "Draft") is "", "Changing profiles retained private Ask text.");
        Property(service, "State", PlayerState.Expanded);
        Call(service, "SyncCompanion");
        Require(!stage.View.Available, "The new profile inherited the old playback attempt.");
    }

    // -- The player under test --

    private sealed record Part(double X, double Y, double W, double H)
    {
        public string Focus { get; init; } = "";
        public int Width { get; init; }
        public int Height { get; init; }
        public double Alpha { get; init; }
    }

    private sealed class Stage : IDisposable
    {
        private readonly Window _owner;
        private readonly ConcurrentDictionary<string, TaskCompletionSource<Part>> _queries = new();
        private readonly TaskCompletionSource _scriptReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private (double Width, double Height) _size;

        internal Stage(Window owner, PlayerService service, MpvVideoWindow video, MpvPlayer mpv, Server server, SettingsService settings)
        {
            _owner = owner; Service = service; Video = video; Mpv = mpv; Server = server; Settings = settings;
            Panel = new(this, "_companionPanel"); Card = new(this, "_companionCard");
            mpv.ScriptMessageReceived += OnMessage;
        }

        internal PlayerService Service { get; }
        internal MpvVideoWindow Video { get; }
        internal MpvPlayer Mpv { get; }
        internal Server Server { get; }
        internal SettingsService Settings { get; }
        internal Surface Panel { get; }
        internal Surface Card { get; }
        internal WatchCompanionSession Session => (WatchCompanionSession)Get(Service, "_companion")!;
        internal WatchCompanionView View => (Get(Service, "_companion") as WatchCompanionSession)?.View ?? WatchCompanionView.Hidden;
        internal double Scale => Math.Max(96, GetDpiForWindow(Video.Hwnd)) / 96d;

        private void OnMessage(string[] args)
        {
            if (args.Length == 0) return;
            if (args[0] == "silo-companion-fixture-ready") _scriptReady.TrySetResult();
            else if (args[0] == "silo-companion-fixture" && args.Length > 2 && _queries.TryRemove(args[1], out var waiting))
                waiting.TrySetResult(JsonSerializer.Deserialize<Part>(args[2], new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!);
        }

        internal async Task LoadAsync(PlaybackManager manager)
        {
            var script = Path.Combine(Program.ResultDirectory, "companion-observer.lua");
            await File.WriteAllTextAsync(script, await File.ReadAllTextAsync(Path.Combine(Program.AppDirectory, "libs", "mpv", "scripts", "silo-osc.lua")) + """

                -- Fixture-only observation in the same Lua scope as the real OSC.
                mp.register_script_message('osc-companion-fixture-query', function(id, name)
                    compute_layout()
                    local r = name == 'btn_chip' and (state.companion_chip_rect() or {}) or state.layout[name] or {}
                    mp.commandv('script-message', 'silo-companion-fixture', id, require('mp.utils').format_json({
                        x = r.x or 0, y = r.y or 0, w = r.w or 0, h = r.h or 0, focus = state.controller_focus_name or '',
                        width = state.osd_width, height = state.osd_height, alpha = state.current_alpha}))
                end)
                mp.commandv('script-message', 'silo-companion-fixture-ready')
                """);
            Command(Mpv, "load-script", script);
            await _scriptReady.Task.WaitAsync(TimeSpan.FromSeconds(8));
            var clip = Path.Combine(Program.ResultDirectory, "companion-video.y4m");
            await File.WriteAllBytesAsync(clip, Clip());
            var loaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void Loaded() => loaded.TrySetResult();
            Mpv.FileLoaded += Loaded;
            try { Mpv.LoadFile(clip); await loaded.Task.WaitAsync(TimeSpan.FromSeconds(8)); }
            finally { Mpv.FileLoaded -= Loaded; }
            Call(Service, "StopPlaybackStallWatchdog");
            await Until(() => Mpv.GetPropertyFlag("vo-configured"), "The synthetic video did not settle.");
            // What a real load leaves behind: the file that is on screen belongs to the session.
            var outputType = typeof(PlayerService).GetNestedType("NativeOutputOwner", BindingFlags.NonPublic)!;
            var output = Activator.CreateInstance(outputType, (Func<bool>)(() => true), Get(Service, "_playbackFileGeneration"), clip)!;
            Set(output, "Session", manager.CurrentSession); Set(output, "FileLoaded", true);
            Set(Service, "_nativeOutputOwner", output);
            Set(Service, "_transportHasFirstOutput", true);
            Call(Service, "SendChapterListToOsc");
            Title();
            Call(Service, "PublishNativeMenuScopes");
        }

        internal async Task ResetAsync(WatchCompanionCapabilityCache capabilities)
        {
            Server.HeldLines = Server.HeldAnswer = null;
            Server.AnswerError = null;
            Server.Sections = Server.Ready;
            Server.Capability = Server.Everything();
            capabilities.Invalidate();
            Service.SetWatchTogetherOverlay(null);
            Set(Service, "_companionJump", null);
            Session.SetEnabled(false); Session.SetEnabled(true);
            Session.Reload();
            Session.Close();
            Service.SetPaused(false);
            await SizeAsync(1440, 810);
        }

        internal void Title() => Mpv.SendScriptMessage("osc-set-title", "The Lantern Coast", "Season 2, Episode 6 · Low Tide");

        internal async Task SizeAsync(double width, double height)
        {
            _size = (width, height);
            var (w, h) = ((int)Math.Round(width * Scale), (int)Math.Round(height * Scale));
            _owner.AppWindow.MoveAndResize(new RectInt32(-20000, -20000, w, h));
            // The video covers the client area: a frame around it would make the picture smaller than the size asked for.
            _owner.AppWindow.ResizeClient(new SizeInt32(w, h));
            Video.SynchronizePosition();
            var last = "";
            try
            {
                await Until(async () =>
                {
                    var part = await QueryAsync("btn_play");
                    last = $"{part.Width}x{part.Height}";
                    return part.Width == w && part.Height == h;
                }, $"The video did not take the size {w}x{h}.");
            }
            catch (InvalidOperationException ex) { throw new InvalidOperationException($"{ex.Message} It has {last}."); }
            // The controls are drawn for the new size a moment after they know it.
            await Task.Delay(250);
            Mpv.SendScriptMessage("osc-show");
        }

        internal async Task PlayAtAsync(double seconds)
        {
            Service.SetPaused(false);
            await SeekAsync(seconds);
            await Until(() => !Mpv.IsPaused, "The clip did not play.");
        }

        internal async Task SeekAsync(double seconds)
        {
            Service.RequestUserSeek(seconds);
            Require(Get(Service, "_companionReplayLine") == null, "An ordinary seek retained a dialogue hold.");
            await Until(() => Math.Abs(Mpv.Position - seconds) <= 3 && Math.Abs(Service.UserSeekPosition - seconds) <= 3, $"The clip did not reach {seconds}.");
        }

        internal async Task OpenAsync(CompanionTab tab)
        {
            Session.SelectTab(tab);
            if (!View.Open) Session.Toggle();
            await Until(() => Panel.Shown && Panel.Root.ActualHeight > 0 && View.ActiveTab == tab, $"The panel did not open on {tab}.");
        }

        internal async Task TabAsync(string name)
        {
            var button = Panel.Named(name) ?? throw new InvalidOperationException($"There is no tab {name}.");
            Invoke(button);
            await Until(() => WatchCompanionText.Tab(View.ActiveTab) == name, $"The tab {name} was not chosen.");
        }

        internal async Task<Part> QueryAsync(string name)
        {
            var id = Guid.NewGuid().ToString("N");
            var waiting = _queries[id] = new(TaskCreationOptions.RunContinuationsAsynchronously);
            try { Mpv.SendScriptMessage("osc-companion-fixture-query", id, name); return await waiting.Task.WaitAsync(TimeSpan.FromSeconds(4)); }
            finally { _queries.TryRemove(id, out _); }
        }

        internal Task<Part> PartAsync(string name) => WaitPartAsync(name, true);

        internal async Task<Part> WaitPartAsync(string name, bool present)
        {
            Part? part = null;
            await Until(async () => (part = await QueryAsync(name)).W > 0 == present, $"The controls {(present ? "never drew" : "kept")} {name}.");
            return part!;
        }

        // The order in which the video window hands one clean click to the controls.
        internal async Task PressAsync(Part part)
        {
            var (x, y) = (Number(part.X + part.W / 2), Number(part.Y + part.H / 2));
            Mpv.SendScriptMessage("osc-mouse-move", x, y, "true");
            Mpv.SendScriptMessage("osc-mouse-down", x, y);
            Mpv.SendScriptMessage("osc-mouse-up", x, y);
            Mpv.SendScriptMessage("osc-video-click", x, y);
            await Task.Delay(120);
        }

        internal async Task FocusAsync(string name)
        {
            var button = Panel.Named(name) ?? throw new InvalidOperationException($"There is no {name} to focus.");
            await Until(() => button.Focus(FocusState.Keyboard) && Panel.FocusedName == name && OwnFocus() != 0, $"{name} took no focus.");
        }

        internal async Task KeyAsync(nuint key, Func<bool> done, string message)
        {
            var target = OwnFocus();
            Require(target != 0, "No window of the fixture has the thread's focus.");
            Require(PostMessageW(target, 0x0100, key, 1), "Could not deliver a key to the owned window.");
            await Until(done, message);
            PostMessageW(target, 0x0101, key, unchecked((nint)0xC0000001u));
            await Task.Delay(40);
        }

        /// <summary>Two looks at the same layout, so nothing on the way is measured.</summary>
        internal async Task Settle()
        {
            for (var pass = 0; pass < 40; pass++)
            {
                var before = Panel.Shown ? Panel.Layout() : "";
                await Task.Delay(60);
                if (pass > 1 && before == (Panel.Shown ? Panel.Layout() : "")) return;
            }
        }

        /// <summary>12 px from the right, 72 from the top, 372 wide, and clear of the controls (player-hud.css <c>.hud-drawer</c>).</summary>
        internal void CheckSidePanel(string when)
        {
            var bounds = Panel.Over(Video.Hwnd, Scale);
            var bottom = _size.Height - bounds.Y - bounds.Height;
            Require(Math.Abs(bounds.X - (_size.Width - 12 - 372)) <= 1 && Math.Abs(bounds.Y - 72) <= 1 && Math.Abs(bounds.Width - 372) <= 1 && bottom >= 95,
                $"The side panel is in the wrong place ({when}): {bounds} over {_size}.");
            var outline = Panel.Outline;
            Require(Math.Abs(outline.Width - bounds.Width * Scale) <= 2 && Math.Abs(outline.Height - bounds.Height * Scale) <= 2, $"The panel's outline does not fit it ({when}): {outline}.");
        }

        internal async Task TryPicture(string name)
        {
            try { await Picture(name); }
            catch (Exception ex) { Program.Log("No failure picture: " + ex.GetType().Name + " " + ex.Message); }
        }

        /// <summary>The video with its controls, and the companion's windows over it at their own places.</summary>
        internal async Task Picture(string name, bool panel = true)
        {
            // The pointer rests on the picture, so no control is lit by it.
            Mpv.SendScriptMessage("osc-mouse-move", Number(_size.Width / 4), Number(_size.Height / 2), "true");
            Mpv.SendScriptMessage("osc-show");
            await Until(async () => (await QueryAsync("btn_play")).Alpha > .99, "The controls did not show.");
            var path = Path.Combine(Program.ResultDirectory, name + ".png");
            Command(Mpv, "screenshot-to-file", path, "window");
            int width, height; byte[] pixels;
            using (var read = new MemoryStream(await File.ReadAllBytesAsync(path)).AsRandomAccessStream())
            {
                var decoder = await BitmapDecoder.CreateAsync(read);
                (width, height) = ((int)decoder.PixelWidth, (int)decoder.PixelHeight);
                pixels = (await decoder.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore, new BitmapTransform(),
                    ExifOrientationMode.IgnoreExifOrientation, ColorManagementMode.DoNotColorManage)).DetachPixelData();
            }
            Require(GetWindowRect(Video.Hwnd, out var frame), "The video window is gone.");
            foreach (var surface in new[] { Card, Panel })
            {
                if (!surface.Shown || (surface == Panel && !panel)) continue;
                var target = new RenderTargetBitmap();
                await target.RenderAsync(surface.Root);
                var over = (await target.GetPixelsAsync()).ToArray();
                Require(GetWindowRect(surface.Hwnd, out var place), "A companion window is gone.");
                int left = place.Left - frame.Left, top = place.Top - frame.Top;
                for (var y = Math.Max(0, -top); y < target.PixelHeight && y + top < height; y++)
                for (var x = Math.Max(0, -left); x < target.PixelWidth && x + left < width; x++)
                {
                    int from = 4 * (y * target.PixelWidth + x), to = 4 * ((y + top) * width + x + left);
                    var keep = 255 - over[from + 3];
                    for (var channel = 0; channel < 3; channel++) pixels[to + channel] = (byte)Math.Min(255, over[from + channel] + pixels[to + channel] * keep / 255);
                }
            }
            for (var alpha = 3; alpha < pixels.Length; alpha += 4) pixels[alpha] = 255;
            using var picture = new MemoryStream();
            using var stream = picture.AsRandomAccessStream();
            var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream);
            encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore, (uint)width, (uint)height, 96, 96, pixels);
            await encoder.FlushAsync();
            await File.WriteAllBytesAsync(path, picture.ToArray());
        }

        public void Dispose() => Mpv.ScriptMessageReceived -= OnMessage;
    }

    /// <summary>One of the companion's windows, read as a viewer sees it. The window itself is internal to the app.</summary>
    private sealed class Surface(Stage stage, string name)
    {
        private object? Window => Get(stage.Service, name);
        internal bool Shown => Window is { } window && Get(window, "Shown") is true;
        internal FrameworkElement Root => (FrameworkElement)Get(Window!, "Root")!;
        internal IntPtr Hwnd => (IntPtr)Get(Window!, "_hwnd")!;
        internal IEnumerable<Button> Buttons => Descendants<Button>(Root);
        internal TextBox Box => Descendants<TextBox>(Root).Single();
        internal string FocusedName => FocusManager.GetFocusedElement(Root.XamlRoot) is FrameworkElement focused ? AutomationProperties.GetName(focused) : "";

        /// <summary>The part of the window that shows and takes clicks, in pixels.</summary>
        internal Windows.Foundation.Rect Outline => GetWindowRgnBox(Hwnd, out var box) == 0 ? default : new(box.Left, box.Top, box.Right - box.Left, box.Bottom - box.Top);

        internal Button? Named(string name) => Buttons.FirstOrDefault(button => Shows(button) && AutomationProperties.GetName(button).StartsWith(name, StringComparison.Ordinal))
            ?? ButtonWith(name);
        internal Button? ButtonWith(string text) => Buttons.FirstOrDefault(button => Shows(button) &&
            Descendants<TextBlock>(button).Any(block => block.Text.StartsWith(text, StringComparison.Ordinal)));
        internal TextBlock? Text(string part) => Shown ? Descendants<TextBlock>(Root).FirstOrDefault(block => Shows(block) && block.Text.Contains(part, StringComparison.Ordinal)) : null;

        internal Windows.Foundation.Rect Place(FrameworkElement element) =>
            element.TransformToVisual(Root).TransformBounds(new(0, 0, element.ActualWidth, element.ActualHeight));

        /// <summary>Whether an element lies wholly inside the scrolling part it is in.</summary>
        internal bool InView(FrameworkElement element)
        {
            for (var parent = VisualTreeHelper.GetParent(element); parent != null; parent = VisualTreeHelper.GetParent(parent))
                if (parent is ScrollViewer viewer)
                {
                    var place = element.TransformToVisual(viewer).TransformBounds(new(0, 0, element.ActualWidth, element.ActualHeight));
                    return place.Top >= -1 && place.Bottom <= viewer.ActualHeight + 1;
                }
            return true;
        }

        internal Windows.Foundation.Rect Over(IntPtr video, double scale)
        {
            Require(GetWindowRect(video, out var frame), "The video window is gone.");
            Require(GetWindowRect(Hwnd, out var own), "A companion window is gone.");
            return new((own.Left - frame.Left) / scale, (own.Top - frame.Top) / scale, (own.Right - own.Left) / scale, (own.Bottom - own.Top) / scale);
        }

        /// <summary>The parts that must not move while a tab loads: the window, its title, its Close, its rail and the scope line.</summary>
        internal Dictionary<string, Windows.Foundation.Rect> Places(string title, string? scope = null)
        {
            Require(GetWindowRect(Hwnd, out var own), "The panel is gone.");
            var places = new Dictionary<string, Windows.Foundation.Rect>
            {
                ["window"] = new(own.Left, own.Top, own.Right - own.Left, own.Bottom - own.Top),
                ["title"] = Place(Text(title)!), ["close"] = Place(Named("Close")!), ["tabs"] = Place(Named("So far")!),
            };
            if (scope != null) places["scope"] = Place(Text(scope)!);
            return places;
        }

        internal string Layout() => string.Join("|", Descendants<FrameworkElement>(Root).Where(element => element is TextBlock or Button && Shows(element))
            .Select(element => { var place = Place(element); return $"{place.X:0.#},{place.Y:0.#},{place.Width:0.#},{place.Height:0.#}"; }));
    }

    /// <summary>
    /// Watches this process alone. The companion opens over a player that is not in the foreground here, so it must not take it.
    /// When another application closes, Windows can hand the foreground to the fixture's own window; from then on the panel may.
    /// </summary>
    private sealed class ForegroundProbe : IDisposable
    {
        private readonly IntPtr _main, _hook;
        private readonly ConcurrentQueue<IntPtr> _taken = new();
        private readonly WinEventCallback _callback;

        internal ForegroundProbe(IntPtr main)
        {
            _main = main;
            _callback = (_, _, hwnd, _, _, _, _) => _taken.Enqueue(hwnd);
            _hook = SetWinEventHook(3, 3, IntPtr.Zero, _callback, (uint)Environment.ProcessId, 0, 0);
            Require(_hook != IntPtr.Zero, "Cannot observe the fixture's foreground events.");
        }

        internal void Complete()
        {
            if (_taken.TryPeek(out var first) && first == _main)
            {
                Program.Log("ENVIRONMENT: Windows gave the fixture window the foreground, so whether the companion takes it was not judged.");
                return;
            }
            Require(_taken.IsEmpty, "A companion window took the foreground from another application.");
            Program.Log("PASS: Watch Companion windows never took the foreground from another application.");
        }

        public void Dispose() { UnhookWinEvent(_hook); GC.KeepAlive(_callback); }
    }

    // -- The scripted server --

    private sealed class Server : IWatchCompanionApi
    {
        internal WatchCompanionCapability Capability = Everything();
        internal Func<WatchCompanionReadRequest, WatchCompanionSections> Sections = Ready;
        internal TaskCompletionSource? HeldLines, HeldAnswer;
        internal Exception? AnswerError;
        internal readonly List<WatchQuestion> Questions = [];

        public Task<WatchCompanionCapability> GetCapabilityAsync(ApiIdentityContext owner, CancellationToken ct) => Task.FromResult(Capability);

        public async Task<WatchDialogueLines> GetDialogueLinesAsync(ApiIdentityContext owner, string contentId, int fileId, int atSeconds, string? language, CancellationToken ct)
        {
            if (HeldLines is { } held) await held.Task.WaitAsync(ct).ConfigureAwait(false);
            return new()
            {
                State = "ready", Language = "en",
                Lines = [
                    new() { Text = "Nobody leaves the harbour tonight.", StartSeconds = atSeconds - 20, EndSeconds = atSeconds - 18 },
                    new() { Text = "Then who lit the lamp? I saw it burning from the ridge, and I was not the only one who did.", StartSeconds = atSeconds - 12, EndSeconds = atSeconds - 8 },
                    new() { Text = "Ask your sister.", StartSeconds = atSeconds - 4, EndSeconds = atSeconds - 3 },
                ],
            };
        }

        public Task<WatchCompanionSections> GetSectionsAsync(ApiIdentityContext owner, WatchCompanionReadRequest request, CancellationToken ct) => Task.FromResult(Sections(request));
        public Task<WatchRecapSection> RequestRecapAsync(ApiIdentityContext owner, WatchRecapRequest request, CancellationToken ct) => Task.FromResult(State("preparing"));
        public Task<WatchEarlierEpisodes> GetEarlierAsync(ApiIdentityContext owner, string contentId, int fileId, string? cursor, CancellationToken ct) => Task.FromResult(new WatchEarlierEpisodes
        {
            Page = new() { HasMore = true, NextCursor = "next" },
            Items = [
                new() { Episode = Episode(2, 2), Events = [new() { Text = "The lighthouse keeper vanished the night before the regatta.", Line = new() { Text = "His boat is still tied up.", StartSeconds = 412 } }] },
                new() { Episode = Episode(2, 1), Synopsis = "Mara returns to the coast after nine years away and finds her family's boatyard sold." },
            ],
        });

        public async Task<WatchAnswer> AskAsync(ApiIdentityContext owner, WatchQuestion question, CancellationToken ct)
        {
            lock (Questions) Questions.Add(question);
            if (HeldAnswer is { } held) await held.Task.WaitAsync(ct).ConfigureAwait(false);
            if (AnswerError is { } error) throw error;
            return new()
            {
                State = "ready",
                Answer = "Tomas hid it behind the lamp before the storm [1]. Mara had already seen him carry the box up the stairs, and she told the council so [2][3].",
                Coverage = new() { EpisodesTotal = 5, EpisodesRead = 4, Partial = true, PlayingSubtitles = "ready" },
                Sources = [
                    new() { N = 1, FileId = PlayingFile.ToString(), ContentId = "episode:s02e06", Season = 2, Episode = 6, StartSeconds = 700, Text = "I put it where the light would hide it." },
                    new() { N = 2, FileId = "48100", ContentId = "episode:s02e03", Season = 2, Episode = 3, StartSeconds = 1322, Text = "He went up with a box and came down with nothing." },
                    new() { N = 3, FileId = "48105", ContentId = "episode:s02e05", Season = 2, Episode = 5, StartSeconds = 288, Text = "You will tell them what you told me, all of it, from the stairs to the lamp." },
                ],
            };
        }

        internal static WatchCompanionCapability Everything() => new() { State = "available", Allowed = true, JustSaid = true, Recaps = true, Ask = true, TextProvider = "set", Revision = "r1" };
        internal static WatchCompanionSections Ready(WatchCompanionReadRequest request) => Make(Previously(), soFar: request.AtSeconds == null ? null : SoFar("ready", request.AtSeconds.Value));
        internal static WatchCompanionSections Make(WatchRecapSection previously, WatchRecapSection? lastSeason = null, WatchRecapSection? soFar = null, bool earlier = false) =>
            new() { Previously = previously, LastSeason = lastSeason ?? State("empty", "not_a_premiere"), SoFar = soFar, EarlierAvailable = earlier };
        internal static WatchRecapSection State(string state, string? reason = null) => new() { State = state, Reason = reason };

        internal static WatchRecapSection Previously() => new()
        {
            State = "ready", Language = "en",
            Bullets = [
                Bullet("Mara found the letter her mother never sent.", 3, "It was addressed to me. All this time.", 330),
                Bullet("The council voted to close the harbour after the second fire.", 4, "Then the harbour closes at dusk.", 1518),
                new() { Text = "Tomas sold his share of the boat and told nobody.", Episode = Episode(2, 4) },
                Bullet("Iris learned who lights the lamp on the cliff.", 5, "You could have told me it was you.", 2204),
            ],
        };

        internal static WatchRecapSection Translated(WatchRecapSection section, bool original)
        {
            section.Language = "fr";
            section.Translation = original ? null : new() { State = "ready", Language = "en" };
            return section;
        }

        internal static WatchRecapSection LastSeason(bool opened) => new()
        {
            State = "ready", Language = "en", Range = new() { Season = 1, FirstEpisode = 8, LastEpisode = 10 },
            Bullets = opened ? [
                new() { Text = "The ship left port without its captain.", Episode = Episode(1, 8), Line = new() { Text = "Cast off. We are not waiting.", StartSeconds = 611 } },
                new() { Text = "The boatyard burned, and the insurance had lapsed a week before.", Episode = Episode(1, 10), Line = new() { Text = "A week, Tomas.", StartSeconds = 2477 } },
            ] : null,
        };

        internal static WatchRecapSection SoFar(string state, double upTo) => new()
        {
            State = state, Language = "en", UpToSeconds = Math.Min(upTo, 630), Exact = state == "ready",
            Events = [
                new() { Text = "The ferry is held at the quay.", Line = new() { Text = "Nobody boards.", StartSeconds = 96 } },
                new() { Text = "Iris follows her brother to the old customs house and hears him bargain for the keys.", Line = new() { Text = "Name a price.", StartSeconds = 250 } },
                new() { Text = "Mara reaches the lighthouse and finds the door open.", Line = new() { Text = "Hello?", StartSeconds = 588 } },
            ],
        };

        private static WatchRecapEpisode Episode(int season, int number) => new() { Id = $"episode:s{season:00}e{number:00}", Season = season, Number = number };
        private static WatchRecapBullet Bullet(string text, int episode, string line, double at) => new() { Text = text, Episode = Episode(2, episode), Line = new() { Text = line, StartSeconds = at } };
    }

    private sealed class Wire : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Require(request.RequestUri!.Host == "companion.fixture.invalid", "The fixture attempted external networking.");
            var path = request.RequestUri.AbsolutePath;
            if (path.Contains("/settings/", StringComparison.Ordinal)) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("{}") });
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    path.EndsWith("/capabilities", StringComparison.Ordinal) ? """{"allowed":true,"state":"available","protocol_versions":[3],"features":["fixed_media_file_v1"],"installation_id":"11111111-1111-4111-8111-111111111111"}"""
                    : path.EndsWith("/start", StringComparison.Ordinal) ? """
                        {"protocol_version":3,"outcome":"playable","session_id":"companion-fixture","playback_plan":{
                        "plan_id":"companion-plan","plan_attempt_key":"synthetic","session_id":"companion-fixture","effective_media_file_id":48213,
                        "delivery":"original_http","stream":{"url":"https://companion.fixture.invalid/unused.y4m"},
                        "timeline":{"can_seek_anywhere":true},"source":{"duration_seconds":1500},
                        "selected_tracks":{"audio":null,"subtitle":null},"subtitle":{"mode":"off","inventory":[]}}}
                        """
                    : request.Method == HttpMethod.Delete ? """{"outcome":"stopped"}""" : """{"outcome":"applied"}""", Encoding.UTF8, "application/json"),
            });
        }
    }

    // -- Helpers --

    /// <summary>25 minutes at one frame a second: a dusk sky over a darker coast, so the controls have a picture behind them.</summary>
    private static byte[] Clip()
    {
        const int width = 64, height = 36;
        using var clip = new MemoryStream();
        clip.Write(Encoding.ASCII.GetBytes($"YUV4MPEG2 W{width} H{height} F1:1 Ip A1:1 C420jpeg\n"));
        var frame = new byte[width * height * 3 / 2];
        for (var y = 0; y < height; y++)
        for (var x = 0; x < width; x++) frame[y * width + x] = (byte)(y < 24 ? 120 - 2 * y + x / 4 : 46 - x / 8);
        Array.Fill(frame, (byte)140, width * height, width * height / 4);
        Array.Fill(frame, (byte)118, width * height * 5 / 4, width * height / 4);
        for (var index = 0; index < 1500; index++) { clip.Write(Encoding.ASCII.GetBytes("FRAME\n")); clip.Write(frame); }
        return clip.ToArray();
    }

    private static MemberInfo Member(object target, string name)
    {
        for (var type = target.GetType(); type != null; type = type.BaseType)
        {
            if (type.GetField(name, Any) is { } field) return field;
            if (type.GetProperty(name, Any) is { } property) return property;
        }
        throw new MissingMemberException(target.GetType().Name, name);
    }
    private static object? Get(object target, string name) => Member(target, name) is FieldInfo field ? field.GetValue(target) : ((PropertyInfo)Member(target, name)).GetValue(target);
    private static void Set(object target, string name, object? value) => ((FieldInfo)Member(target, name)).SetValue(target, value);
    private static void Property(object target, string name, object value) => target.GetType().GetProperty(name)!.SetValue(target, value);
    private static object? Call(object target, string method, params object?[] arguments) => target.GetType().GetMethod(method, Any)!.Invoke(target, arguments);
    private static void Command(MpvPlayer player, params string[] arguments) =>
        Require(typeof(MpvPlayer).GetMethod("Command", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(player, [arguments]) is true, "A fixture command failed: " + arguments[0]);
    private static string Number(double value) => value.ToString(System.Globalization.CultureInfo.InvariantCulture);

    private static void Invoke(Button button) =>
        ((IInvokeProvider)FrameworkElementAutomationPeer.CreatePeerForElement(button).GetPattern(PatternInterface.Invoke)).Invoke();

    private static bool Shows(UIElement element)
    {
        for (DependencyObject? at = element; at != null; at = VisualTreeHelper.GetParent(at))
            if (at is UIElement { Visibility: Visibility.Collapsed }) return false;
        return element is not FrameworkElement sized || sized.ActualWidth > 0 && sized.ActualHeight > 0;
    }

    private static IEnumerable<T> Descendants<T>(DependencyObject root) where T : DependencyObject
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
        {
            var child = VisualTreeHelper.GetChild(root, index);
            if (child is T match) yield return match;
            foreach (var descendant in Descendants<T>(child)) yield return descendant;
        }
    }

    private static bool Near(Windows.Foundation.Rect one, Windows.Foundation.Rect other) =>
        Math.Abs(one.X - other.X) <= 1 && Math.Abs(one.Y - other.Y) <= 1 && Math.Abs(one.Width - other.Width) <= 1 && Math.Abs(one.Height - other.Height) <= 1;

    private static void Same(Dictionary<string, Windows.Foundation.Rect> before, Dictionary<string, Windows.Foundation.Rect> after, string tab)
    {
        foreach (var (name, place) in before)
            // Text grows with its words; where it starts is what must stay.
            Require(name is "title" or "scope" ? Math.Abs(place.X - after[name].X) <= .5 && Math.Abs(place.Y - after[name].Y) <= .5 : Near(place, after[name]),
                $"{tab}: the {name} moved when the tab loaded: {place} -> {after[name]}.");
    }

    private static nint OwnFocus()
    {
        var target = GetFocus();
        GetWindowThreadProcessId(target, out var process);
        return process == (uint)Environment.ProcessId ? target : 0;
    }

    private static void Require(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
    private static Task Until(Func<bool> ready, string message) => Until(() => Task.FromResult(ready()), message);
    private static async Task Until(Func<Task<bool>> ready, string message)
    {
        var watch = Stopwatch.StartNew();
        while (!await ready())
        {
            if (watch.Elapsed > TimeSpan.FromSeconds(12)) throw new InvalidOperationException(message);
            await Task.Delay(25);
        }
    }

    [StructLayout(LayoutKind.Sequential)] private struct NativeRect { internal int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hwnd, out NativeRect rect);
    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern int GetWindowRgnBox(IntPtr hwnd, out NativeRect box);
    [DllImport("user32.dll")] private static extern nint GetFocus();
    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate void WinEventCallback(IntPtr hook, uint evt, IntPtr hwnd, int obj, int child, uint thread, uint time);
    [DllImport("user32.dll")] private static extern IntPtr SetWinEventHook(uint min, uint max, IntPtr module, WinEventCallback callback, uint process, uint thread, uint flags);
    [DllImport("user32.dll")] private static extern bool UnhookWinEvent(IntPtr hook);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint hwnd, out uint process);
    [DllImport("user32.dll")] private static extern bool PostMessageW(nint hwnd, uint message, nuint key, nint flags);
}
