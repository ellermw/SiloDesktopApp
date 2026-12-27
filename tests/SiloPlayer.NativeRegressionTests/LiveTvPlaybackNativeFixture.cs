using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using SiloPlayer;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.LiveTv;
using SiloPlayer.Core.Services.Tv;
using SiloPlayer.Helpers;
using SiloPlayer.Player;
using SiloPlayer.Services;
using SiloPlayer.ViewModels;
using Windows.Graphics.Imaging;
using Windows.Storage;
using Windows.Storage.Streams;

/// <summary>
/// Live channels in the real shell, player service, relay, libmpv and on-screen controls, off-screen,
/// against a server on this machine (<see cref="LiveTvPlaybackServer"/>) whose streams are made in code.
/// Presses go through the video window, as the viewer's do. No account, tuner or real server.
/// </summary>
internal static partial class LiveTvPlaybackNativeFixture
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
    private const int PageUp = 0x21, PageDown = 0x22, Space = 0x20;

    internal static async Task RunAsync()
    {
        using var server = new LiveTvPlaybackServer(
        [
            new("a", "Harbour One", "5.1", "blue", 210) { Program = "The Lighthouse", OpensIn = 4.5 },
            new("b", "Garden", "6", "green", 100) { Program = "The Kitchen Garden", Size = (720, 576), OpensIn = 1.5 },
            new("c", "News Now", "7", "red", 0) { Program = "Evening Report" },
            new("d", "Cinema West", "8", "purple", 280) { Program = "Night Train" },
            new("e", "Open Studio", "9", "orange", 35),
            new("f", "Arena Sports", "10", "teal", 170) { Program = "The Final", Refusal = (409, "tv_stream_limit_reached", "source") },
        ], await LogoAsync());
        await WatchAsync(server, viewer => viewer.RunAsync());
    }

    /// <summary>A viewer signed in to this server, in the real shell.</summary>
    /// <param name="more">What this test has registered beside the player.</param>
    private static async Task WatchAsync(LiveTvPlaybackServer server, Func<Viewer, Task> watch, Action<IServiceCollection>? more = null)
    {
        var servicesField = typeof(App).GetField("_services", BindingFlags.NonPublic | BindingFlags.Static)!;
        var mainProperty = typeof(App).GetProperty(nameof(App.MainWindowInstance))!;
        var (previous, previousMain) = (servicesField.GetValue(null), mainProperty.GetValue(null));
        using var http = new HttpClient();
        var api = new SiloApiClient(http);
        api.SetBaseUrl(server.Origin);
        using var auth = new AuthService(api, new AuthApi(api));
        auth.SetTokens("fixture-access", "fixture-refresh", 3600);
        auth.SetCurrentUser(new() { Id = "fixture", Username = "Fixture", Role = "user" });
        auth.SelectProfile("fixture", profile: new() { Id = "fixture", Name = "Fixture", IsPrimary = true });
        var local = new SettingsService(Path.Combine(Program.ResultDirectory, "live-settings"));
        var saved = local.Load();
        saved.SiloCastEnabled = false;
        local.Save(saved);
        var services = new ServiceCollection()
            .AddSingleton(api).AddSingleton(auth).AddSingleton(local).AddSingleton(http)
            .AddSingleton<CredentialStore>().AddSingleton<AuthApi>().AddSingleton<SettingsApi>().AddSingleton<CatalogApi>()
            .AddSingleton<RequestsApi>().AddSingleton<NotificationsApi>().AddSingleton<PlaybackApi>().AddSingleton<HistoryImportApi>()
            .AddSingleton<WatchProvidersApi>().AddSingleton<RecommendationsApi>().AddSingleton<CollectionsApi>()
            .AddSingleton<EventChannelClient>().AddSingleton<ThemeService>().AddSingleton<AccessibilityService>()
            .AddSingleton<NavigationService>().AddSingleton<MainViewModel>().AddSingleton<SettingsViewModel>()
            .AddSingleton<CardOverlayService>().AddSingleton<UICustomizationService>().AddSingleton<ToastService>()
            .AddSingleton<EpisodeSpoilerPreferences>().AddSingleton<PlayerService>()
            .AddSingleton<TvPlaybackApi>().AddSingleton(sp => new TvPlaybackGate(api, sp.GetRequiredService<TvPlaybackApi>()))
            .AddSingleton<ILiveChannelPlayer, LiveChannelPlayer>()
            .AddSingleton<SiloPlayer.Services.LiveTv.IScheduledChannelPlayer, ScheduledChannelPlayer>()
            .AddSingleton<SiloPlayer.Services.SiloCast.SiloCastReceiverService>()
            .AddSingleton(new ImageService(Path.Combine(Program.ResultDirectory, "live-images")))
            .AddSingleton<ItemDetailPrefetchCache>().AddTransient<ProfileSelectViewModel>().AddTransient<ServerSelectViewModel>();
        more?.Invoke(services);
        await using var provider = services.BuildServiceProvider();
        servicesField.SetValue(null, provider);
        MainWindow? window = null;
        try
        {
            window = new MainWindow();
            mainProperty.SetValue(null, window);
            // With a Live page in the app the shell has the page's own row instead.
            Require((NavigationViewItem?)Get(window, "_liveChannelNavItem") is not { Visibility: Visibility.Visible }, "The Live row was there before the server said that there are channels.");
            var nav = (NavigationView)((FrameworkElement)window.Content).FindName("NavView");
            var loaded = (RoutedEventHandler)typeof(MainWindow).GetMethod("NavView_Loaded", Private)!.CreateDelegate(typeof(RoutedEventHandler), window);
            nav.Loaded -= loaded; // Never run the installed-account startup path in this fixture.
            window.AppWindow.Move(new(-20000, -20000));
            window.AppWindow.ResizeClient(new(1440, 900));
            window.AppWindow.Show(false);
            window.ShowMainNavigation();
            provider.GetRequiredService<NavigationService>().Navigate(typeof(Page));
            await Task.Delay(300);
            var service = provider.GetRequiredService<PlayerService>();
            Call(service, "EnsureMpvInitialized");
            using var screen = await Screen.OpenAsync(service);
            await watch(new(window, nav, provider, service, server, screen, auth));
        }
        finally
        {
            if (window != null)
            {
                window.Close();
                await Task.Delay(120);
            }
            mainProperty.SetValue(null, previousMain);
            servicesField.SetValue(null, previous);
        }
    }

    /// <summary>What a viewer does and sees, one after another as in one evening.</summary>
    private sealed partial class Viewer(MainWindow window, NavigationView nav, IServiceProvider provider, PlayerService service,
        LiveTvPlaybackServer server, Screen screen, AuthService auth)
    {
        private MpvPlayer Mpv => screen.Mpv;

        internal Task RunAsync() => StepsAsync(
            TheSidebarRowOpensTheLastChannel, ChannelUpShowsNoBlack, QuickPressesLandOnTheLast, ARefusedChannelGoesBack, ADropoutPlaysOn, AnOutageIsSaid,
            AChangeOfShapeLoadsOnce, APauseGoesOn, AnEndIsSaidAndTriedAgain, BeingOutrankedLeavesThePlayer, ExitStopsTheSession, DelayedLiveRequestsKeepTheirOrder, ARefusalStandsOnTheCover,
            AHangingSourceHoldsNothingUp, ProfileChoiceOwnsLiveStop, NothingOfTheLibraryWasAsked, NoAddressWasLogged);

        private async Task StepsAsync(params Func<Task>[] steps)
        {
            var failures = new List<string>();
            foreach (var step in steps)
            {
                try { await step(); }
                catch (Exception error)
                {
                    failures.Add(step.Method.Name);
                    Program.Log($"FAIL: {step.Method.Name}: {error}");
                    try { await screen.CaptureAsync("failed-" + step.Method.Name + ".png"); }
                    catch (InvalidOperationException) { }
                    if (provider.GetService<SiloPlayer.Services.LiveTv.ITvChannelTray>() != null && Tray != null) await CaptureListAsync("failed-list-" + step.Method.Name + ".png");
                }
            }
            Require(failures.Count == 0, "Live channels failed: " + string.Join(", ", failures));
        }

        private async Task TheSidebarRowOpensTheLastChannel()
        {
            var row = (NavigationViewItem)Get(window, "_liveChannelNavItem")!;
            await Until(() => row.Visibility == Visibility.Visible, "The Live row did not come.");
            await CaptureAsync(nav, "live-row.png");
            // WinUI gives a navigation row no way to be pressed from code: this is what its press runs.
            Require(await (Task<bool>)Call(service, "WatchLastChannelAsync", CancellationToken.None)!, "The row had no channel to open.");

            var pressed = Stopwatch.StartNew();
            var first = await screen.Until(state => state.Cover, "No cover came up after the press.");
            // With nothing in mpv yet: a cover the script holds is not one the viewer sees.
            while (!await screen.ShowsExitAsync()) Require(pressed.ElapsedMilliseconds < 3000, "The window stayed black after the press, without an Exit.");
            var seen = pressed.ElapsedMilliseconds;
            Require(service.IsLiveTv && service.State == PlayerState.Expanded && service.ContentId == null, "The channel was not opened as a live one.");
            var dressed = await screen.Until(state => state.Cover && state.Program == "The Lighthouse" && state.Logo && state.Status.Length > 0, "The cover never had all of its channel.");
            Require(dressed.TileAt == first.TileAt, $"The cover moved as its text came: {first.TileAt} to {dressed.TileAt}.");
            await Task.Delay(500);
            await screen.CaptureAsync("live-cover.png");
            await Watching("a");
            Require(service.Title == "Harbour One", "The player's title is not the channel's name.");
            var start = JsonDocument.Parse(server.Calls.Single(call => call.Path == "/api/v2/tv/channels/a/session").Body).RootElement;
            Require(start.GetProperty("installation_id").GetString() == LiveTvPlaybackServer.Installation && start.GetProperty("client_capabilities").EnumerateObject().Any() == false
                && !start.TryGetProperty("max_timeshift_window_seconds", out _) && !start.TryGetProperty("replace_session_id", out _), "The first start does not say what it should: " + start);
            Require(server.Count("GET", "/api/v2/tv/capabilities") == 1, "The capability was read more than once.");

            var hud = await screen.ShowControls();
            Require(hud.Name == "Harbour One" && hud.AtLive && hud.Rects.ContainsKey("btn_live_up"), "The live controls are not up.");
            await screen.CaptureAsync("live-hud-wide.png");
            window.AppWindow.ResizeClient(new(620, 480));
            await screen.Until(state => state.Width < 700, "The video did not follow the window.");
            await Task.Delay(400);
            await screen.ShowControls();
            await screen.CaptureAsync("live-hud-narrow.png");
            window.AppWindow.ResizeClient(new(1440, 900));
            await screen.Until(state => state.Width > 1200, "The video did not follow the window back.");
            await Until(() => server.Calls.Any(call => call.Method == "PUT" && call.Path.Contains("tv.last_channel", StringComparison.Ordinal)), "The channel was not kept as the last one.");
            Program.Log($"PASS: the sidebar row comes with the capability and its press opens the last channel: the cover is on the screen after {seen} ms and does not move, then the first picture, controls wide and narrow, one capability read, the start's body, last channel kept.");
        }

        private async Task ChannelUpShowsNoBlack()
        {
            var before = server.Latest;
            await using var film = screen.Film();
            await Task.Delay(200);
            Press(PageUp);
            await screen.Until(state => state.Cover && state.Name == "Garden" && state.Copy && state.Program.Length > 0, "The cover of the next channel did not come up over the last picture.");
            await Task.Delay(400);
            await screen.CaptureAsync("live-switch-mid.png");
            await Watching("b");
            await Task.Delay(300);
            var frames = await film.StopAsync();
            Require(frames.Count > 20, $"Only {frames.Count} frames were seen of the switch.");
            // The dimmed copy of the last picture is about 45 here, and what a first tune shows is under 10.
            var dark = frames.Where(frame => frame.Light < 25).ToArray();
            Require(dark.Length == 0, $"{dark.Length} of {frames.Count} frames of the switch were dark, from {dark.FirstOrDefault().At} to {dark.LastOrDefault().At} ms after the film began, down to {dark.Select(frame => frame.Light).DefaultIfEmpty().Min():0}.");
            var start = server.Calls.Single(call => call.Path == "/api/v2/tv/channels/b/session");
            Require(JsonDocument.Parse(start.Body).RootElement.GetProperty("replace_session_id").GetString() == before.Id, "The switch did not name the session it takes the place of.");
            Require(server.Count("DELETE", "/api/v2/tv/sessions/" + before.Id) == 0 && before.EndReason == "replaced", "The session before was stopped by hand.");
            Program.Log($"PASS: channel up shows the last picture until the next channel's, in {frames.Count} frames (darkest {frames.Min(frame => frame.Light):0}), with the old session named and left to the server.");
        }

        private async Task QuickPressesLandOnTheLast()
        {
            var started = server.Started.Count;
            using var pulse = new Pulse(window.DispatcherQueue);
            for (var press = 0; press < 3; press++) Press(PageUp);
            await Watching("e");
            var starts = server.Started.Skip(started).Select(session => session.ChannelId).ToArray();
            Require(starts.Length <= 2 && starts[^1] == "e" && !starts.Contains("d"), "Three quick presses started " + string.Join(", ", starts) + ".");
            Require(pulse.LongestMs < 250, $"The window stood still for {pulse.LongestMs} ms during a change of channel.");
            var hud = await screen.ShowControls();
            Require(hud.Program == "" && hud.Unlisted.Length > 0, "A channel without a guide does not say so.");
            await screen.CaptureAsync("live-hud-unlisted.png");
            Program.Log($"PASS: three quick presses land on the third channel with {starts.Length} start(s); the window's longest pause was {pulse.LongestMs} ms.");
        }

        private async Task ARefusedChannelGoesBack()
        {
            Press(PageUp);
            await Until(() => Toasts().Any(text => text.Contains("10 Arena Sports", StringComparison.Ordinal)), "The refused change was not said.");
            await Watching("e");
            // Counted from the channel that refused, for a while: it is not the end of the lineup.
            server["a"].OpensIn = 0;
            Press(PageUp);
            await Watching("a");
            Program.Log("PASS: a refused change says why and goes back to the picture; the next press counts from the refused channel.");
        }

        private async Task ADropoutPlaysOn()
        {
            var session = server.Latest;
            session.DropOut(1);
            var last = 0d;
            var from = Mpv.GetPropertyDouble("time-pos");
            for (var watched = Stopwatch.StartNew(); watched.Elapsed < TimeSpan.FromSeconds(10); await Task.Delay(40))
            {
                var at = Mpv.GetPropertyDouble("time-pos");
                Require(at >= last - 0.01, $"The picture's time fell from {last:0.00} to {at:0.00} at the dropout.");
                last = at;
            }
            Require(last - from > 8.5 && session.MasterReads == 1 && server.Latest == session, $"The dropout was not played through: {last - from:0.0} s in 10 s, {session.MasterReads} loads.");
            Program.Log($"PASS: a source that came back with new timestamps plays on without a load, its time only rising ({last - from:0.0} s in 10 s).");
        }

        private async Task AnOutageIsSaid()
        {
            var session = server.Latest;
            session.Reconnecting = true;
            session.DropOut(9);
            await screen.Until(state => state.Trouble.Length > 0, "The outage was not said.", 12);
            await screen.Until(state => state.Ring && state.Trouble.Length > 0, "The standing picture shows no ring.", 14);
            await Task.Delay(500);
            await screen.CaptureAsync("live-reconnecting.png");
            session.Reconnecting = false;
            await screen.Until(state => !state.Ring && state.Trouble.Length == 0, "The outage is still said after the picture went on.", 14);
            var at = Mpv.GetPropertyDouble("time-pos");
            await Until(() => Mpv.GetPropertyDouble("time-pos") > at + 0.5, "The picture did not go on after the outage.");
            await Until(() => server.Calls.Any(call => call.Path.EndsWith("/heartbeat", StringComparison.Ordinal) && Number(call.Body, "stall_count") > 0), "The stall was not reported.");
            Require(server.Latest == session && session.EndReason == null, "The outage cost the session.");
            Program.Log("PASS: an outage says that it is reconnecting over the standing picture, goes on by itself and is counted in the heartbeat.");
        }

        private async Task AChangeOfShapeLoadsOnce()
        {
            var session = server.Latest;
            var loads = session.MasterReads;
            session.ChangeShape(960, 544);
            await Until(() => Mpv.GetPropertyDouble("width") == 960, "The new shape did not come.", 12);
            await Watching("a");
            await Task.Delay(1000);
            Require(session.MasterReads == loads + 1 && server.Latest == session, $"The retired epoch was loaded {session.MasterReads - loads} times.");
            Program.Log("PASS: a stream that changed its shape is loaded once more on the same session.");
        }

        private async Task APauseGoesOn()
        {
            await screen.Until(state => !state.Cover && !state.Ring, "The picture does not run.");
            var session = server.Latest;
            var loads = session.MasterReads;
            Press(Space);
            await Until(() => Mpv.IsPaused && service.IsPaused, "Space did not pause the channel.");
            var at = Mpv.GetPropertyDouble("time-pos");
            await Task.Delay(1500);
            Press(Space);
            await Until(() => !Mpv.IsPaused && Mpv.GetPropertyDouble("time-pos") > at + 0.3, "Space did not play the channel on.");
            Require(Mpv.GetPropertyDouble("time-pos") < at + 3 && session.MasterReads == loads, "A short pause did not go on where it stood.");
            Press(Space);
            await Until(() => Mpv.IsPaused, "Space did not pause the channel again.");
            await Task.Delay(12_500);
            Press(Space);
            await Until(() => Toasts().Any(text => text.Contains("no rewind", StringComparison.Ordinal)), "Picking up at live after a long pause was not said.");
            await screen.Until(state => !state.Cover && state.AtLive, "The channel did not come back at live.");
            await Until(() => service.LiveChannelForTests()?.Snapshot() is { HasPicture: true, Window: { } live } now && live.End - now.Position < 11, "The channel is still behind live.");
            Require(server.Latest == session, "The pause cost the session.");
            Program.Log("PASS: a short pause goes on where it stood; a longer one picks up at live and says so.");
        }

        private async Task AnEndIsSaidAndTriedAgain()
        {
            var ended = server.Latest;
            ended.End("stopped_by_admin");
            var state = await screen.Until(state => state.Cover && state.Retry, "The end was not said.");
            Require(state.Title.Length > 0 && state.Detail.Length > 0, "The end says nothing.");
            await Task.Delay(500);
            await screen.CaptureAsync("live-ended.png");
            await ClickAsync("btn_live_retry");
            await Watching("a");
            Require(server.Latest != ended, "Try again started nothing.");
            Program.Log("PASS: a channel stopped by an administrator says so over its last picture, stays, and Try again starts it.");
        }

        private async Task BeingOutrankedLeavesThePlayer()
        {
            server.Latest.End("outranked");
            await Until(() => service.State == PlayerState.Idle && !service.IsLiveTv, "The player stayed after its stream was given away.");
            await Until(() => Toasts().Any(text => text.Contains("The channel stopped", StringComparison.Ordinal)), "Why the player closed was not said.");
            Program.Log("PASS: a stream given to somebody else leaves the player and says why.");
        }

        private async Task ExitStopsTheSession()
        {
            await provider.GetRequiredService<ILiveChannelPlayer>().OpenAsync(new("c", auth.SelectedProfileId));
            await Watching("c");
            var session = server.Latest;
            await screen.ShowControls();
            await ClickAsync("btn_exit");
            await Until(() => service.State == PlayerState.Idle && !service.IsLiveTv, "Exit did not leave the channel.");
            await Until(() => server.Count("DELETE", "/api/v2/tv/sessions/" + session.Id) == 1, "Exit did not stop the session.");
            Require(!(await screen.QueryAsync()).On, "The live controls outlived the channel.");
            var reads = server.Calls.Count;
            await Task.Delay(2500);
            var after = server.Calls.Skip(reads).Where(call => call.Path.Contains("/tv/", StringComparison.Ordinal)).ToArray();
            Require(after.Length == 0 && server.Count("DELETE", "/api/v2/tv/sessions/" + session.Id) == 1, "The channel is still being asked for: " + string.Join(", ", after.Select(call => call.ToString())));
            Program.Log("PASS: Exit leaves with one stop of the session, and nothing is asked afterwards.");
        }

        private async Task WithHeldReply(string method, string path, Func<Task> request, Func<Task, Task> meanwhile)
        {
            var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            server.BeforeReply = call => call.Method == method && call.Path == path && reached.TrySetResult() ? release.Task : Task.CompletedTask;
            try
            {
                var pending = request();
                await reached.Task.WaitAsync(TimeSpan.FromSeconds(8));
                await meanwhile(pending);
                release.SetResult();
                await pending;
            }
            finally
            {
                server.BeforeReply = null;
                release.TrySetResult();
            }
        }

        private async Task DelayedLiveRequestsKeepTheirOrder()
        {
            var player = provider.GetRequiredService<ILiveChannelPlayer>();
            Task Open(string id) => player.OpenAsync(new(id, auth.SelectedProfileId));
            provider.GetRequiredService<TvPlaybackGate>().Invalidate();
            await WithHeldReply("GET", "/api/v2/tv/capabilities", () => Open("a"), _ => service.CloseAsync());
            Require(!service.IsLiveTv, "A capability reply reopened Live after Close.");

            server.LastChannel = "a";
            await WithHeldReply("GET", "/api/v2/settings/values/effective",
                () => (Task)Call(service, "WatchLastChannelAsync", CancellationToken.None)!, _ => Open("d"));
            Require(service.LiveChannelForTests()?.ChannelId == "d", "An old last-channel lookup replaced a newer pick.");

            // Hold D's actual five-second save across catch-up and the next eligible channel.
            var api = provider.GetRequiredService<SiloApiClient>();
            const string setting = "/api/v2/settings/values/tv.last_channel";
            var writes = server.Count("PUT", setting);
            await WithHeldReply("PUT", setting, () => Watching("d"), async watching =>
            {
                await watching;
                Require(api.TryInvalidateAccessContext(api.CaptureContext(), out _, transportCatchUp: true), "Could not simulate catch-up.");
                await Open("c");
                await Watching("c");
                await Until(() => (string?)Get(service.LiveChannelForTests()!, "_remembered") == "c", "C never became eligible for saving.");
                Require(server.Count("PUT", setting) == writes + 1, "C overtook the pending write for D.");
            });
            await Until(() => server.LastChannel == "c", "The latest channel was not saved after catch-up.");

            var previous = server.Latest;
            Task reopen = Task.CompletedTask;
            server.SingleStream = true;
            try
            {
                await WithHeldReply("DELETE", "/api/v2/tv/sessions/" + previous.Id, service.CloseAsync, async closing =>
                {
                    await closing;
                    reopen = Open("d");
                    Require(!reopen.IsCompleted && !service.IsLiveTv, "Live reopened before its stream was released.");
                });
                await reopen;
                await Watching("d");
            }
            finally
            {
                server.SingleStream = false;
                await service.CloseAsync();
            }
        }

        private async Task ARefusalStandsOnTheCover()
        {
            await provider.GetRequiredService<ILiveChannelPlayer>().OpenAsync(new("f", auth.SelectedProfileId));
            await screen.Until(state => state.Cover && state.Retry && state.Title.Length > 0 && state.Program.Length > 0, "The refusal was not said on the cover.");
            await Task.Delay(500);
            await screen.CaptureAsync("live-refused.png");
            window.AppWindow.ResizeClient(new(620, 480));
            await screen.Until(state => state.Width < 700, "The video did not follow the window.");
            await Task.Delay(500);
            await screen.CaptureAsync("live-refused-narrow.png");
            window.AppWindow.ResizeClient(new(1440, 900));
            await screen.Until(state => state.Width > 1200, "The video did not follow the window back.");
            Press(PageDown);
            await Watching("e");
            Program.Log("PASS: a refusal with no picture before it stands on the cover with Try again, and the channel keys work from it.");
        }

        private async Task AHangingSourceHoldsNothingUp()
        {
            server["d"].OpensIn = server["c"].OpensIn = 0;
            server.Latest.Hangs = true;
            // mpv has an open request at the relay, and the relay at the server, for as long as it hangs.
            await screen.Until(state => state.Ring, "The hanging source did not stop the picture.", 14);
            var clock = Stopwatch.StartNew();
            Press(PageDown);
            await Watching("d");
            var changed = clock.ElapsedMilliseconds;
            Require(changed < 4000, $"Leaving a source that hangs took {changed} ms.");
            var session = server.Latest;
            session.Hangs = true;
            await screen.Until(state => state.Ring, "The second hanging source did not stop the picture.", 14);
            clock.Restart();
            // What closing the window waits for.
            await (Task)Call(window, "DrainPlaybackForCloseAsync")!;
            var closed = clock.ElapsedMilliseconds;
            Require(closed < 2500 && service.State == PlayerState.Idle, $"Closing over a source that hangs took {closed} ms.");
            await Until(() => Mpv.GetPropertyText("idle-active") == "yes", "mpv still waits for the source.", 2);
            Require(server.Count("DELETE", "/api/v2/tv/sessions/" + session.Id) == 1, "The app would have closed before the session was stopped.");
            Program.Log($"PASS: with a source that hangs, the next channel plays after {changed} ms and closing the app takes {closed} ms, with the session stopped.");
        }

        private async Task ProfileChoiceOwnsLiveStop()
        {
            await provider.GetRequiredService<ILiveChannelPlayer>().OpenAsync(new("c", auth.SelectedProfileId));
            await Watching("c");
            var session = server.Latest;
            service.SetState(PlayerState.Minimized);
            Call(window, "SwitchProfile_Click", window, new RoutedEventArgs());
            var page = (SiloPlayer.Views.ProfileSelectPage)provider.GetRequiredService<NavigationService>().Frame!.Content;
            var choose = page.ViewModel.BeforeProfileSwitch!;
            using (await choose("fixture"))
                auth.SelectProfile("fixture", keepIdentity: true);
            Require(service.IsLiveTv && service.State == PlayerState.Minimized && server.Latest == session &&
                server.Count("DELETE", "/api/v2/tv/sessions/" + session.Id) == 0, "Opening the picker or reselecting the profile stopped Live.");
            using (await choose("second"))
                Require(!service.IsLiveTv && service.State == PlayerState.Idle && server.Count("DELETE", "/api/v2/tv/sessions/" + session.Id) == 1,
                    "A different profile did not retire the channel exactly once.");

            var player = provider.GetRequiredService<ILiveChannelPlayer>();
            await player.OpenAsync(new("c", auth.SelectedProfileId));
            await Watching("c");
            var disconnected = server.Latest;
            var path = "/api/v2/tv/sessions/" + disconnected.Id;
            server.RejectLiveStops = true;
            try
            {
                await page.ViewModel.SelectProfileCommand.ExecuteAsync(new SiloPlayer.Core.Models.Auth.Profile { Id = "second", Name = "Second" })
                    .WaitAsync(TimeSpan.FromSeconds(8));
                Require(auth.SelectedProfileId == "fixture" && service.State == PlayerState.Idle && disconnected.EndReason == null &&
                    server.Count("DELETE", path) == 2, "Failed Live stops were treated as confirmed.");
            }
            finally { server.RejectLiveStops = false; }
            using (await choose("second"))
                Require(disconnected.EndReason == "stopped" && server.Count("DELETE", path) == 3,
                    "Retrying the profile choice did not stop the original session after connectivity returned.");

            await player.OpenAsync(new("c", auth.SelectedProfileId));
            await Watching("c");
            var attempts = 0;
            var slowStop = new LiveSessionStop(Task.FromException(new InvalidOperationException("Offline")), async () =>
            {
                if (++attempts > 1) return;
                using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                try { await Task.Delay(Timeout.Infinite, budget.Token); }
                finally { await Task.Delay(200); } // The transport has to unwind after cancellation.
            });
            Call(service.LiveChannelForTests()!, "ProgramStopping", slowStop);
            var destination = new SiloPlayer.Core.Models.Auth.Profile { Id = "second", Name = "Second" };
            await page.ViewModel.SelectProfileCommand.ExecuteAsync(destination);
            Require(auth.SelectedProfileId == "fixture" && attempts == 0, "The first failed stop bypassed retry.");
            var retry = page.ViewModel.SelectProfileCommand.ExecuteAsync(destination);
            Button? stay = null;
            await Until(() => (stay = VisualTreeHelper.GetOpenPopupsForXamlRoot(page.XamlRoot)
                .SelectMany(popup => Descendants(popup.Child)).OfType<Button>()
                .FirstOrDefault(button => button.Content as string == "Stay on this profile")) != null,
                "A slow DELETE never offered cleanup recovery.", 9);
            Require(slowStop.Completion.IsCanceled && !retry.IsCompleted && auth.SelectedProfileId == "fixture",
                "Cleanup recovery was offered before cancellation settled.");
            ((Microsoft.UI.Xaml.Automation.Provider.IInvokeProvider)new Microsoft.UI.Xaml.Automation.Peers.ButtonAutomationPeer(stay!)
                .GetPattern(Microsoft.UI.Xaml.Automation.Peers.PatternInterface.Invoke)).Invoke();
            await retry.WaitAsync(TimeSpan.FromSeconds(3));
            using (await choose("second"))
                Require(attempts == 2 && auth.SelectedProfileId == "fixture", "Staying did not preserve the failed DELETE for retry.");

            Task<IDisposable?>? switching = null;
            await WithHeldReply("POST", "/api/v2/tv/channels/d/session", () => player.OpenAsync(new("d", auth.SelectedProfileId)), async _ =>
            {
                await page.ViewModel.SelectProfileCommand.ExecuteAsync(new SiloPlayer.Core.Models.Auth.Profile { Id = "second", Name = "Second" })
                    .WaitAsync(TimeSpan.FromSeconds(8));
                Require(auth.SelectedProfileId == "fixture" && page.ViewModel.CanUseProfileCards && page.ViewModel.ErrorMessage != null,
                    "A timed-out start transferred the identity or prevented retry.");
                switching = choose("second");
                Require(!switching.IsCompleted && service.State == PlayerState.Idle && !service.IsLiveTv,
                    "Retry forgot the pending start after Live detached.");
            });
            using (await switching!)
                Require(server.Latest.ChannelId == "d" && server.Count("DELETE", "/api/v2/tv/sessions/" + server.Latest.Id) == 1,
                    "The abandoned start was not stopped before the switch.");

            await player.OpenAsync(new("c", auth.SelectedProfileId));
            await Watching("c");
            service.SetState(PlayerState.Minimized);
            var stop = "/api/v2/tv/sessions/" + server.Latest.Id;
            await WithHeldReply("POST", "/api/v2/tv/channels/d/session", () => player.OpenAsync(new("d", auth.SelectedProfileId)), async pending =>
            {
                await pending;
                service.SetState(PlayerState.Minimized);
                await WithHeldReply("DELETE", stop, () =>
                {
                    Call(page, "SignOutButton_Click", page, new RoutedEventArgs());
                    return Task.CompletedTask;
                }, async _ =>
                {
                    await player.OpenAsync(new("d", auth.SelectedProfileId));
                    Require(!service.IsLiveTv && auth.SelectedProfileId == "fixture", "Sign-out retired the owner or admitted another start during DELETE.");
                });
                await Task.Delay(5500);
                Require(auth.SelectedProfileId == "fixture", "Sign-out abandoned the pending live start at the profile-switch deadline.");
            });
            await Until(() => auth.SelectedProfileId == null, "The picker did not finish signing out.");
            Require(server.Count("DELETE", stop) == 1, "Picker sign-out did not send exactly one live stop.");
            Require(server.Latest.ChannelId == "d" && server.Count("DELETE", "/api/v2/tv/sessions/" + server.Latest.Id) == 1,
                "Sign-out did not stop the session returned by the late start.");
        }

        private Task NothingOfTheLibraryWasAsked()
        {
            var library = server.Calls.Where(call => call.Path.StartsWith("/api/v2/playback", StringComparison.Ordinal) && call.Path != "/api/v2/playback/capabilities"
                || call.Path.StartsWith("/api/v2/progress", StringComparison.Ordinal) || call.Path.StartsWith("/api/v2/watch/", StringComparison.Ordinal)).ToArray();
            Require(library.Length == 0, "A live channel asked for playback of the library: " + string.Join(", ", library.Select(call => call.ToString())));
            Require(server.StreamReadsWithAccount == 0, "The stream was asked for with the account's credential.");
            Program.Log("PASS: no playback, progress or watch route was called for a channel, and its stream was read without the account.");
            return Task.CompletedTask;
        }

        private static Task NoAddressWasLogged()
        {
            foreach (var path in Directory.EnumerateFiles(Program.ResultDirectory, "*", SearchOption.AllDirectories).Where(path => Path.GetExtension(path) is ".txt" or ".log" or ".json" or ".jsonl"))
            {
                using var reader = new StreamReader(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
                var text = reader.ReadToEnd();
                Require(!text.Contains(LiveTvPlaybackServer.GrantPrefix, StringComparison.Ordinal), "The stream's address is in " + Path.GetFileName(path) + ".");
                Require(!text.Contains("Invalid video timestamp", StringComparison.Ordinal) && !text.Contains("audio timestamp", StringComparison.OrdinalIgnoreCase), "mpv found a break in the stream's time.");
            }
            Program.Log("PASS: no log has the stream's address, and mpv found no break in its time.");
            return Task.CompletedTask;
        }

        /// <summary>The channel's own picture runs, and the cover has gone.</summary>
        private async Task Watching(string channel)
        {
            await Until(() => service.LiveChannelForTests() is { } live && live.ChannelId == channel && live.Snapshot().HasPicture, $"Channel {channel} did not play.", 14);
            await screen.Until(state => !state.Cover && state.Alpha <= 0, $"The cover stayed over channel {channel}.");
            var at = Mpv.GetPropertyDouble("time-pos");
            await Until(() => Mpv.GetPropertyDouble("time-pos") > at + 0.1, $"The picture of channel {channel} does not move.");
        }

        private void Press(int key) => SendMessageW(screen.Video.Hwnd, 0x0100, new(key), IntPtr.Zero);

        private async Task ClickAsync(string button)
        {
            var state = await screen.QueryAsync();
            Require(state.Rects.TryGetValue(button, out var where), $"There is no {button}.");
            var at = new IntPtr((int)(where.Y + where.H / 2) << 16 | (int)(where.X + where.W / 2));
            SendMessageW(screen.Video.Hwnd, 0x0200, IntPtr.Zero, at);
            SendMessageW(screen.Video.Hwnd, 0x0201, new(1), at);
            SendMessageW(screen.Video.Hwnd, 0x0202, IntPtr.Zero, at);
        }

        private string[] Toasts()
        {
            if (Get(provider.GetRequiredService<ToastService>(), "_container") is not DependencyObject container) return [];
            return [.. Descendants(container).OfType<TextBlock>().Select(text => text.Text)];
        }

        private static double Number(string body, string name)
        {
            using var json = JsonDocument.Parse(body);
            return json.RootElement.TryGetProperty(name, out var value) ? value.GetDouble() : 0;
        }
    }

    // --- the screen

    private readonly record struct Rect(double X, double Y, double W, double H);

    /// <summary>The timeline: where its bar and its thumb are on the screen, and what it says.</summary>
    private sealed record Timeline(bool Seekable, double Behind, string Clock, bool Back, bool Forward, double From, double To, double Y, double Thumb, bool Held);

    private sealed record State(bool On, bool Cover, double Alpha, string Title, string Detail, string Status, bool Retry, string Name, string Program,
        string Unlisted, bool AtLive, bool Ring, string Trouble, bool Logo, bool Copy, (double X, double Y) TileAt, double Width, Timeline Bar, Dictionary<string, Rect> Rects)
    {
        /// <summary>A scheduled channel's program has the library's controls, and this is where its channel is.</summary>
        internal bool Scheduled { get; init; }
        internal double Edge { get; init; }
        internal double Length { get; init; }
        internal (double From, double To, double Y) Seek { get; init; }
    }

    /// <summary>The video window as the viewer sees it, and what the real controls script holds.</summary>
    private sealed class Screen : IDisposable
    {
        private readonly ConcurrentDictionary<string, TaskCompletionSource<JsonElement>> _asked = new();

        internal MpvPlayer Mpv { get; }
        internal MpvVideoWindow Video { get; }

        private Screen(PlayerService service)
        {
            Mpv = (MpvPlayer)Get(service, "_mpv")!;
            Video = (MpvVideoWindow)Get(service, "_videoWindow")!;
        }

        internal static async Task<Screen> OpenAsync(PlayerService service)
        {
            var screen = new Screen(service);
            var mpv = screen.Mpv;
            mpv.SetProperty("ao", "null");
            mpv.SetProperty("osd-fonts-dir", Path.Combine(Program.AppDirectory, "Assets", "Fonts"));
            mpv.SetProperty("osd-font", "Plus Jakarta Sans");
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            mpv.ScriptMessageReceived += message =>
            {
                if (message is ["silo-fixture-live-ready"]) ready.TrySetResult();
                else if (message is ["silo-fixture-live", var request, var json] && screen._asked.TryRemove(request, out var asked)) asked.TrySetResult(JsonDocument.Parse(json).RootElement.Clone());
            };
            var script = Path.Combine(Program.ResultDirectory, "live-tv-observer.lua");
            await File.WriteAllTextAsync(script, await File.ReadAllTextAsync(Path.Combine(Program.AppDirectory, "libs", "mpv", "scripts", "silo-osc.lua")) + """

                -- Fixture only: what the real script holds, asked from the same scope.
                mp.register_script_message('fixture-live-query', function(request)
                    compute_layout()
                    local live, rects = state.live_tv, {}
                    for name, r in pairs(state.layout) do
                        if type(r) == 'table' and r.w and r.h then rects[name] = { x = r.x or 0, y = r.y or 0, w = r.w, h = r.h } end
                    end
                    local column = live.column or {}
                    mp.commandv('script-message', 'silo-fixture-live', request, require('mp.utils').format_json({
                        on = live.on == true, cover = live.cover.on == true, alpha = live.cover_alpha, title = live.cover.title or '', detail = live.cover.detail or '',
                        status = live.cover.status or '', retry = (live.cover.retry or '') ~= '', name = live.hud.name or '', program = live.hud.program or '',
                        unlisted = live.hud.unlisted or '', at_live = (live.program or live.bar).at_live == true, ring = live.stall.ring == true, trouble = live.stall.text or '',
                        logo = live.tiles.cover ~= nil, copy = live.frame ~= nil, tile_x = column.tile_x or -1, tile_y = column.tile_y or -1,
                        width = state.osd_width or 0, rects = rects,
                        scheduled = live.program ~= nil, edge = live.program and live.program.edge or 0, length = state.duration or 0,
                        seek_from = (state.layout.seek_bar or {}).x1 or -1, seek_to = (state.layout.seek_bar or {}).x2 or -1, seek_y = (state.layout.seek_bar or {}).draw_y or -1,
                        bar = { seekable = live.bar.seekable == true, behind = live.bar.behind or 0, clock = live.bar.clock or '', back = live.bar.back == true,
                            forward = live.bar.forward == true, from = (state.layout.live_bar or {}).x1 or -1, to = (state.layout.live_bar or {}).x2 or -1,
                            y = (state.layout.live_bar or {}).y or -1, thumb = live.thumb_x or -1, held = state.dragging_seek == true } }))
                end)
                -- The machine's own pointer is elsewhere, and Windows would say at once that it left.
                mp.register_script_message('fixture-live-point', function(x, y)
                    state.mouse_x, state.mouse_y, state.mouse_in_window = tonumber(x), tonumber(y), true
                    show_osc()
                    state.current_alpha = 1
                    request_tick()
                end)
                mp.register_script_message('fixture-live-show', function()
                    show_osc()
                    state.current_alpha = 1
                    request_tick()
                end)
                mp.commandv('script-message', 'silo-fixture-live-ready')
                """);
            Require(Call(mpv, "Command", (object)new[] { "load-script", script }) is true, "The controls did not load.");
            await ready.Task.WaitAsync(TimeSpan.FromSeconds(8));
            return screen;
        }

        internal async Task<State> QueryAsync()
        {
            var request = Guid.NewGuid().ToString("N");
            var asked = _asked[request] = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Mpv.SendScriptMessage("fixture-live-query", request);
            var json = await asked.Task.WaitAsync(TimeSpan.FromSeconds(5));
            string Text(string name) => json.GetProperty(name).GetString()!;
            bool Is(string name) => json.GetProperty(name).GetBoolean();
            double Number(string name) => json.GetProperty(name).GetDouble();
            var bar = json.GetProperty("bar");
            double Of(string name) => bar.GetProperty(name).GetDouble();
            bool Has(string name) => bar.GetProperty(name).GetBoolean();
            // An empty Lua table is written as a list.
            var rects = json.GetProperty("rects") is { ValueKind: JsonValueKind.Object } named
                ? named.EnumerateObject().ToDictionary(rect => rect.Name, rect => new Rect(rect.Value.GetProperty("x").GetDouble(), rect.Value.GetProperty("y").GetDouble(),
                    rect.Value.GetProperty("w").GetDouble(), rect.Value.GetProperty("h").GetDouble())) : [];
            return new(Is("on"), Is("cover"), Number("alpha"), Text("title"), Text("detail"), Text("status"), Is("retry"), Text("name"), Text("program"), Text("unlisted"),
                Is("at_live"), Is("ring"), Text("trouble"), Is("logo"), Is("copy"), (Number("tile_x"), Number("tile_y")), Number("width"),
                new(Has("seekable"), Of("behind"), bar.GetProperty("clock").GetString()!, Has("back"), Has("forward"), Of("from"), Of("to"), Of("y"), Of("thumb"), Has("held")), rects)
            {
                Scheduled = Is("scheduled"), Edge = Number("edge"), Length = Number("length"), Seek = (Number("seek_from"), Number("seek_to"), Number("seek_y")),
            };
        }

        internal async Task<State> Until(Func<State, bool> wanted, string message, double seconds = 8)
        {
            State state;
            var clock = Stopwatch.StartNew();
            while (!wanted(state = await QueryAsync()))
            {
                Require(clock.Elapsed.TotalSeconds < seconds, message + " " + (state with { Rects = [] }));
                await Task.Delay(25);
            }
            return state;
        }

        internal async Task<State> ShowControls()
        {
            Mpv.SendScriptMessage("fixture-live-show");
            await Task.Delay(250);
            return await QueryAsync();
        }

        internal async Task CaptureAsync(string name)
        {
            var (pixels, width, height) = await Task.Run(Shot);
            await SaveAsync(name, pixels, width, height);
        }

        internal static async Task SaveAsync(string name, byte[] pixels, int width, int height)
        {
            var folder = await StorageFolder.GetFolderFromPathAsync(Path.GetFullPath(Program.ResultDirectory));
            var file = await folder.CreateFileAsync(name, CreationCollisionOption.ReplaceExisting);
            using var stream = await file.OpenAsync(FileAccessMode.ReadWrite);
            var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream);
            encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore, (uint)width, (uint)height, 96, 96, pixels);
            await encoder.FlushAsync();
        }

        /// <summary>What the window shows, as Windows has it on the screen: mpv's own screenshot needs a picture, and a cover has none.</summary>
        internal (byte[] Pixels, int Width, int Height) Shot() => ShotOf(Video.Hwnd);

        internal static (byte[] Pixels, int Width, int Height) ShotOf(IntPtr hwnd)
        {
            Require(GetClientRect(hwnd, out var client) && client.Right > 0 && client.Bottom > 0, "The window has no size.");
            var (width, height) = (client.Right, client.Bottom);
            var context = CreateCompatibleDC(IntPtr.Zero);
            var bitmap = CreateDIBSection(context, [40, width, -height, 1 | 32 << 16, 0, 0, 0, 0, 0, 0], 0, out var bits, IntPtr.Zero, 0);
            var before = SelectObject(context, bitmap);
            try
            {
                const uint clientOnly = 1, asComposed = 2;
                Require(PrintWindow(hwnd, context, clientOnly | asComposed), "Windows could not copy the window.");
                var pixels = new byte[width * height * 4];
                Marshal.Copy(bits, pixels, 0, pixels.Length);
                return (pixels, width, height);
            }
            finally
            {
                SelectObject(context, before);
                DeleteObject(bitmap);
                DeleteDC(context);
            }
        }

        /// <summary>Whether the Exit's own pixels are on the screen.</summary>
        internal async Task<bool> ShowsExitAsync()
        {
            if (!(await QueryAsync()).Rects.TryGetValue("btn_exit", out var exit)) return false;
            var (pixels, width, height) = await Task.Run(Shot);
            for (var y = (int)exit.Y; y < Math.Min(height, exit.Y + exit.H); y++)
                for (var x = (int)exit.X; x < Math.Min(width, exit.X + exit.W); x++)
                    if (pixels[(y * width + x) * 4] > 200) return true;
            return false;
        }

        /// <summary>Takes what the window shows, again and again, until it is stopped.</summary>
        internal Filming Film() => new(this);

        internal sealed class Filming : IAsyncDisposable
        {
            private readonly CancellationTokenSource _stop = new();
            private readonly List<(long At, double Light)> _frames = [];
            private readonly Task _taking;

            internal Filming(Screen screen)
            {
                var clock = Stopwatch.StartNew();
                _taking = Task.Run(async () =>
                {
                    while (!_stop.IsCancellationRequested)
                    {
                        var at = clock.ElapsedMilliseconds;
                        _frames.Add((at, Light(screen.Shot())));
                        await Task.Delay(5);
                    }
                });
            }

            /// <summary>The frames with how light each is where the cover writes nothing: 0 is black, 255 white.</summary>
            internal async Task<List<(long At, double Light)>> StopAsync()
            {
                _stop.Cancel();
                await _taking;
                return _frames;
            }

            // Beside the middle column and below the buttons: both pictures reach there.
            private static double Light((byte[] Pixels, int Width, int Height) frame)
            {
                double sum = 0;
                var count = 0;
                for (var y = frame.Height * 25 / 100; y < frame.Height * 60 / 100; y += 4)
                    for (var x = frame.Width * 18 / 100; x < frame.Width * 30 / 100; x += 4)
                    {
                        var i = (y * frame.Width + x) * 4;
                        sum += (frame.Pixels[i] + frame.Pixels[i + 1] + frame.Pixels[i + 2]) / 3d;
                        count++;
                    }
                return sum / count;
            }

            public async ValueTask DisposeAsync()
            {
                _stop.Cancel();
                try { await _taking; } catch (InvalidOperationException) { }
            }
        }

        public void Dispose() { }
    }

    /// <summary>How long the window's thread was ever busy at a stretch.</summary>
    private sealed class Pulse : IDisposable
    {
        private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer _timer;
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private long _last;

        internal Pulse(Microsoft.UI.Dispatching.DispatcherQueue queue)
        {
            _timer = queue.CreateTimer();
            _timer.Interval = TimeSpan.FromMilliseconds(10);
            _timer.Tick += (_, _) =>
            {
                LongestMs = Math.Max(LongestMs, _clock.ElapsedMilliseconds - _last);
                _last = _clock.ElapsedMilliseconds;
            };
            _timer.Start();
        }

        internal long LongestMs { get; private set; }
        public void Dispose() => _timer.Stop();
    }

    // --- pictures

    /// <summary>A logo as a source sends one: a mark on nothing, wider than high.</summary>
    private static async Task<byte[]> LogoAsync()
    {
        const int width = 240, height = 120;
        var pixels = new byte[width * height * 4];
        for (var y = 0; y < height; y++)
            for (var x = 0; x < width; x++)
            {
                var ring = Math.Abs(Math.Sqrt(Math.Pow(x - 60, 2) + Math.Pow(y - 60, 2)) - 42) < 9;
                var waves = x is > 122 and < 230 && Enumerable.Range(0, 3).Any(wave => Math.Abs(y - 34 - 26 * wave - 7 * Math.Sin(x / 11d)) < 5);
                if (ring || waves) pixels.AsSpan((y * width + x) * 4, 4).Fill(255);
            }
        using var stream = new InMemoryRandomAccessStream();
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream);
        encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Straight, width, height, 96, 96, pixels);
        await encoder.FlushAsync();
        var bytes = new byte[stream.Size];
        stream.Seek(0);
        await stream.AsStreamForRead().ReadExactlyAsync(bytes);
        return bytes;
    }

    private static Task CaptureAsync(FrameworkElement element, string name) => MediaParityNativeFixture.CaptureAsync(element, name);

    // --- small things

    private static IEnumerable<DependencyObject> Descendants(DependencyObject root)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            yield return child;
            foreach (var below in Descendants(child)) yield return below;
        }
    }

    private static SiloPlayer.Services.LiveTv.LiveChannelPlayback? LiveChannelForTests(this PlayerService service)
        => (SiloPlayer.Services.LiveTv.LiveChannelPlayback?)Get(service, "_channel");

    private static object? Get(object target, string name) => target.GetType().GetField(name, Private)!.GetValue(target);
    private static void Set(object target, string name, object? value) => target.GetType().GetField(name, Private)!.SetValue(target, value);
    private static object? Call(object target, string name, params object?[] arguments) => target.GetType().GetMethod(name, Private)!.Invoke(target, arguments);
    private static void Require(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }

    private static async Task Until(Func<bool> condition, string message, double seconds = 8)
    {
        for (var clock = Stopwatch.StartNew(); !condition(); await Task.Delay(25)) Require(clock.Elapsed.TotalSeconds < seconds, message);
    }

    [DllImport("user32.dll")]
    private static extern IntPtr SendMessageW(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect { public int Left, Top, Right, Bottom; }

    [DllImport("user32.dll")] private static extern bool GetClientRect(IntPtr hwnd, out NativeRect rect);
    [DllImport("user32.dll")] private static extern bool PrintWindow(IntPtr hwnd, IntPtr context, uint flags);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr context);
    [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr context, IntPtr item);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr item);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr context);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateDIBSection(IntPtr context, int[] header, uint usage, out IntPtr bits, IntPtr section, uint offset);
}
