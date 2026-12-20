using System.Diagnostics;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using SiloPlayer;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Services;
using SiloPlayer.Helpers;
using SiloPlayer.Player;
using SiloPlayer.Services;
using SiloPlayer.ViewModels;

internal static partial class PlaybackHudCompletionNativeFixture
{
    private const BindingFlags Flags = BindingFlags.Instance | BindingFlags.NonPublic;
    internal static async Task RunAsync()
    {
        using var media = new PlaybackAudioMenuNativeFixture.MediaServer();
        using var wire = new Wire(media.Origin);
        using var http = new HttpClient(wire);
        var api = new SiloApiClient(http); api.SetBaseUrl("https://hud-completion.fixture.invalid");
        using var auth = new AuthService(api, new AuthApi(api));
        auth.SetTokens("fixture-access", "fixture-refresh", 86400);
        auth.SetCurrentUser(new() { Id = "fixture", Username = "Fixture", Role = "user" });
        auth.SelectProfile("fixture", profile: new() { Id = "fixture", Name = "Fixture", IsPrimary = true });
        var settings = new SettingsService(Path.Combine(Program.ResultDirectory, "local"));
        var local = settings.Load(); local.SiloCastEnabled = false; settings.Save(local);
        var slot = typeof(App).GetField("_services", BindingFlags.Static | BindingFlags.NonPublic)!;
        var main = typeof(App).GetProperty(nameof(App.MainWindowInstance))!;
        var original = slot.GetValue(null); var originalMain = main.GetValue(null);
        await using var provider = new ServiceCollection().AddSingleton(api).AddSingleton(auth).AddSingleton(settings).AddSingleton(http)
            .AddSingleton<CredentialStore>().AddSingleton<AuthApi>().AddSingleton<SettingsApi>().AddSingleton<CatalogApi>()
            .AddSingleton<HomeApi>().AddSingleton<RequestsApi>().AddSingleton<NotificationsApi>().AddSingleton<PlaybackApi>().AddSingleton<HistoryImportApi>()
            .AddSingleton<MediaMaintenanceApi>().AddSingleton<WatchTogetherCoordinator>()
            .AddSingleton<WatchProvidersApi>().AddSingleton<RecommendationsApi>().AddSingleton<CollectionsApi>()
            .AddSingleton<EventChannelClient>().AddSingleton<ThemeService>().AddSingleton<AccessibilityService>()
            .AddSingleton<NavigationService>().AddSingleton<MainViewModel>().AddSingleton<SettingsViewModel>()
            .AddSingleton<CardOverlayService>().AddSingleton<UICustomizationService>().AddSingleton<ToastService>()
            .AddSingleton<EpisodeSpoilerPreferences>().AddSingleton<PlayerService>()
            .AddSingleton<SiloPlayer.Services.SiloCast.SiloCastReceiverService>()
            .AddSingleton(new ImageService(Path.Combine(Program.ResultDirectory, "images")))
            .AddSingleton<ItemDetailPrefetchCache>().BuildServiceProvider();
        slot.SetValue(null, provider);
        var service = provider.GetRequiredService<PlayerService>();
        MainWindow? window = null;
        try
        {
            window = new MainWindow(); main.SetValue(null, window);
            var root = (FrameworkElement)window.Content;
            var nav = (NavigationView)root.FindName("NavView");
            nav.Loaded -= (RoutedEventHandler)typeof(MainWindow).GetMethod("NavView_Loaded", Flags)!.CreateDelegate(typeof(RoutedEventHandler), window);
            window.AppWindow.Move(new(-20000, -20000)); window.AppWindow.ResizeClient(new(1440, 900)); window.AppWindow.Show(false);
            await Task.Delay(150);
            var mode = Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") switch
            {
                "episode-air-date-next" => "episode-air-date",
                "live-playback-settings" => "live-playback-settings",
                "next-up-off" => "next-up-off",
                _ => Environment.GetEnvironmentVariable("SILO_HUD_COMPLETION_CASE") ?? "postroll"
            };
            wire.LiveSettings = mode == "live-playback-settings";
            wire.NextUpFixture = mode == "next-up-off";
            if (wire.LiveSettings) api.SetDeviceMetadata("fixture-device", "Fixture", "windows");
            wire.Dates = mode == "episode-air-date";
            if (wire.Dates) local.UiDateFormat = "YYYY-MM-DD";
            wire.HasEpisodes=mode=="metadata";
            wire.HasEpisodeRange = mode == "episode-air-date";
            wire.HasSeries = !wire.LiveSettings && !mode.StartsWith("mini-prepare", StringComparison.Ordinal) && mode != "mini-home-return";
            if(mode.StartsWith("finished-",StringComparison.Ordinal)) await PrepareFinishedPreview(wire,mode);
            var playingId = mode == "mini-home-return" ? "title4" : "episode-1";
            await service.PlayAsync(playingId, fromStart: true);
            await Until(() => service.Mpv != null && !service.IsLoading && service.WatchDetail?.ContentId == playingId && (bool)Field(service,"_transportHasFirstOutput")!, "Actual PlayAsync did not load the fixture title.");
            service.Mpv!.SetProperty("ao", "null"); service.Mpv.SetProperty("loop-file", "inf");
            Call(service, "StopPlaybackStallWatchdog");
            await LoadProductionOsc(service.Mpv);
            Call(service,"SendMarkersToOsc"); await WaitForOscOwner(service);
            Call(service,"PublishPlaybackHudPreferences",service.Mpv);
            if (mode == "episode-air-date")
                await VerifyEpisodeAirDates(service, window, root);
            else if (wire.NextUpFixture)
                await VerifyNextUpOffAsync(service, window, wire, root);
            else if (wire.LiveSettings)
                await VerifyLivePlaybackSettings(service, wire, window, provider.GetRequiredService<SettingsViewModel>());
            else if (mode == "mini-home-return")
            {
                Call(service, "OnScriptMessage", (object)new[] { "silo-minimize" });
                var video = (MpvVideoWindow)Field(service, "_videoWindow")!;
                await Until(() => service.State == PlayerState.Minimized && IsWindowVisible(video.Hwnd), "Mini player did not appear.");
                var host = new StackPanel();
                ((Frame)root.FindName("ContentFrame")).Content = host;
                await Oct24HomeNativeFixture.RunAsync(host, continueWatching: true);
                Check(service.State == PlayerState.Minimized && IsWindowVisible(video.Hwnd), "Mini playback did not survive the Home return.");
            }
            else if (mode.StartsWith("mini-prepare", StringComparison.Ordinal))
                await VerifyMiniPreparation(service, wire, api, window, mode);
            else if (mode == "postroll")
            {
                service.SetNextEpisodeHint("episode-1", "episode-2", "The next episode", "Synthetic Show", null, "Next episode overview", runtimeSeconds: 30, seasonNumber: 1, episodeNumber: 2);
                var position = service.Mpv.Position;
                Call(window, "OnShowPlayingNextRequested", false);
                await Task.Delay(400);
                var video = (MpvVideoWindow)Field(service,"_videoWindow")!;
                var hero = (FrameworkElement)root.FindName("PlayingNextHero");
                Check(hero.ActualHeight<=Math.Min(root.XamlRoot.Size.Height*.3,300)+1,"Next episode artwork exceeds the official 30vh/300px cap.");
                var heroPoint = hero.TransformToVisual(root).TransformPoint(new(0,0));
                GetWindowRect(video.Hwnd, out var bounds);
                var clientOrigin = new Point(); ClientToScreen(WinRT.Interop.WindowNative.GetWindowHandle(window), ref clientOrigin);
                var scale = root.XamlRoot.RasterizationScale;
                Check(bounds.Right <= clientOrigin.X + heroPoint.X * scale - 24, "Finishing video is not beside the next episode.");
                Check(bounds.Right-bounds.Left >= 500*scale && bounds.Top > clientOrigin.Y+100*scale, "Finishing video is still the obsolete corner thumbnail.");
                Check(IsWindowVisible(video.Hwnd) && service.Mpv.Position>position && !service.Mpv.IsPaused, "Post-roll interrupted live finishing playback.");
                await Capture(root,"postroll-large.png",service);
                Program.Log("TRACE: resizing the live post-roll composition.");
                window.AppWindow.ResizeClient(new(800,700)); Program.Log("TRACE: resize returned."); await Task.Delay(300);
                GetWindowRect(video.Hwnd,out bounds);
                heroPoint=hero.TransformToVisual(root).TransformPoint(new(0,0));
                Check(bounds.Bottom<=clientOrigin.Y+heroPoint.Y*scale-8, "Compact finishing preview covers next-item actions or artwork.");
                await Capture(root,"postroll-small.png",service);
                var play=(FrameworkElement)root.FindName("PlayingNextPlayNowButton"); play.StartBringIntoView(); await Task.Delay(250);
                var playPoint=play.TransformToVisual(root).TransformPoint(new(0,0));
                Check(playPoint.Y>=bounds.Bottom-clientOrigin.Y && playPoint.Y+play.ActualHeight<=root.ActualHeight,"Compact next action cannot be brought into view clear of the live HWND.");
                await Capture(root,"postroll-small-actions.png",service);
                Call(window,"OnShowPlayingNextRequested",true); await Task.Delay(100);
                Check(!IsWindowVisible(video.Hwnd), "EOF left the native popup over the next-item actions.");
                await Capture(root,"postroll-ended.png",service);
                // Scrollbar gutter: the ended Playing Next column fits a 1440x900 window with no gutter and scrolls in a 1100x460 one with
                // its text and actions clear of the bar, at default and Extra Large text.
                var nextScroller=(ScrollViewer)root.FindName("PlayingNextScroller");
                window.AppWindow.ResizeClient(new(1440,900)); await Task.Delay(450); root.UpdateLayout();
                ScrollbarGutterSurfaces.Fits(nextScroller,0,"Playing Next, ended, 1440x900");
                await Capture(root,"gutter-playing-next-fits.png");
                window.AppWindow.ResizeClient(new(1100,460)); await Task.Delay(450); root.UpdateLayout();
                var nextHero=(FrameworkElement)root.FindName("PlayingNextHero");
                await ScrollbarGutterSurfaces.OverflowAsync(()=>nextScroller,nextScroller,"Playing Next, ended, 1100x460",root,"gutter-playing-next",
                    (viewer,at)=>{
                        var right=nextHero.TransformToVisual(viewer).TransformBounds(new(0,0,nextHero.ActualWidth,nextHero.ActualHeight)).Right;
                        var room=viewer.ActualWidth-viewer.Padding.Right;
                        Check(right<=room+.5,$"{at}: the gutter cut the picture ({right:0.#} of {room:0.#}).");
                    });
                window.AppWindow.ResizeClient(new(800,700)); await Task.Delay(300);
            }
            else if(mode=="reload-next")
            {
                service.SetNextEpisodeHint(service.ContentId!,"episode-2","Next","Synthetic Show",null,null,seasonNumber:1,episodeNumber:2);
                var starts=wire.Starts;
                var load=(long)Field(service,"_fileLoadGeneration")!;
                var play=(long)Field(service,"_playRequestGeneration")!;
                Call(service,"SetSwitchingContent",true);
                typeof(PlayerService).GetProperty(nameof(PlayerService.IsLoading))!.SetValue(service,true);
                typeof(PlayerService).GetField("_fileLoadGeneration",Flags)!.SetValue(service,load+1);
                Call(service,"OnScriptMessage",(object)new[]{"silo-next-episode","viewer",service.ContentId!,load.ToString(),play.ToString()});
                await Until(()=>wire.Starts==starts+1 && service.ContentId=="episode-2" && !service.IsLoading,
                    "A current viewer Next intent was blocked by a continuing transport reload.");
                service.SetNextEpisodeHint(service.ContentId!,"episode-3","Next","Synthetic Show",null,null,seasonNumber:1,episodeNumber:3);
                starts=wire.Starts; load=(long)Field(service,"_fileLoadGeneration")!; play=(long)Field(service,"_playRequestGeneration")!;
                typeof(PlayerService).GetField("_playRequestGeneration",Flags)!.SetValue(service,play+1);
                Call(service,"OnScriptMessage",(object)new[]{"silo-next-episode","viewer",service.ContentId!,load.ToString(),play.ToString()});
                await Task.Delay(250);
                Check(wire.Starts==starts,"Outgoing Lua intent overrode a newer playback preparation.");
            }
            else if(mode=="stale-timer")
            {
                service.SetNextEpisodeHint(service.ContentId!,"episode-2","Next","Synthetic Show",null,null,seasonNumber:1,episodeNumber:2);
                Call(window,"OnShowPlayingNextRequested",true);
                await Until(()=>Field(window,"_playingNextTimer")!=null,"Ended screen did not start its real countdown once auto-play loaded.");
                var timer=Field(window,"_playingNextTimer");
                Call(window,"StopPlayingNextCountdown");
                typeof(MainWindow).GetField("_playingNextRemaining",Flags)!.SetValue(window,1);
                var starts=wire.Starts;
                Call(window,"PlayingNextTimer_Tick",timer,new object()); await Task.Delay(300);
                Check(wire.Starts==starts,"A retired ended timer advanced the current episode.");
            }
            else if(mode=="stale-wire")
            {
                service.SetNextEpisodeHint(service.ContentId!,"episode-2","Next","Synthetic Show",null,null,seasonNumber:1,episodeNumber:2);
                var starts=wire.Starts;
                var play=(long)Field(service,"_playRequestGeneration")!;
                Call(service,"OnScriptMessage",(object)new[]{"silo-next-episode","automatic","retired-episode","1",play.ToString()});
                await Task.Delay(200);
                Check(wire.Starts==starts,"Late message from an outgoing native load advanced current playback.");
                var load=(long)Field(service,"_fileLoadGeneration")!;
                Call(service,"OnScriptMessage",(object)new[]{"silo-next-episode","automatic",service.ContentId!, (load-1).ToString(System.Globalization.CultureInfo.InvariantCulture),play.ToString()});
                await Task.Delay(200); Check(wire.Starts==starts,"Retired load of the same content advanced its successor.");
            }
            else if(mode=="stale-credits")
            {
                service.SetNextEpisodeHint(service.ContentId!,"episode-2","Next","Synthetic Show",null,null,seasonNumber:1,episodeNumber:2);
                Call(service,"OnScriptMessage",(object)new[]{"silo-next-episode","automatic"});
                // Accepted viewer preparation increments this production owner
                // before the dispatcher can deliver the old Lua intent.
                var generation=(long)Field(service,"_playRequestGeneration")!;
                typeof(PlayerService).GetField("_playRequestGeneration",Flags)!.SetValue(service,generation+1);
                var starts=wire.Starts; await Task.Delay(300);
                Check(wire.Starts==starts,"Retired credits intent advanced a newer preparation owner.");
            }
            else if(mode.StartsWith("credits-autoplay",StringComparison.Ordinal)) await VerifyCreditsAutoPlay(service,wire);
            else if(mode=="metadata")
            {
                await (Task)Call(service,"AutoDetectNextEpisodeAsync",CancellationToken.None)!;
                var data=await QueryOsc(service.Mpv!);
                Check(data.GetProperty("next_title").GetString()=="Raw episode title","Credits title duplicated the formatted season/episode navigation label.");
            }
            else if(mode=="still") await VerifyStill(service,wire,provider.GetRequiredService<EpisodeSpoilerPreferences>());
            else if(mode=="cover") await VerifyCover(service);
            else if(mode.StartsWith("finished-",StringComparison.Ordinal)) await VerifyFinishedPreview(mode,service,wire,window,root,auth);
            else await VerifyAutoplay(service, wire, api, window);
            Program.Log("PASS: HUD_COMPLETION_"+mode+" actual PlaybackManager/PlayerService and native controls.");
        }
        finally
        {
            if (service.State != PlayerState.Idle) await service.CloseAsync();
            Call(service,"ResetFailedMpvInitialization");
            window?.Close(); await Task.Delay(100); main.SetValue(null,originalMain); slot.SetValue(null,original);
        }
    }

    private static async Task VerifyAutoplay(PlayerService service, Wire wire, SiloApiClient api, MainWindow window)
    {
        service.SetStillWatchingThreshold(1);
        void Hint(string next) => service.SetNextEpisodeHint(service.ContentId!,next,"Next","Synthetic Show",null,null,seasonNumber:1,episodeNumber:2);
        async Task Loaded(string id) { await Until(()=>service.ContentId==id && !service.IsLoading && service.Mpv?.GetPropertyFlag("idle-active")==false && (bool)Field(service,"_transportHasFirstOutput")!,"Successor did not finish loading: "+id); Call(service,"StopPlaybackStallWatchdog"); await WaitForOscOwner(service); }
        Hint("episode-2");
        await service.ContinuePlayingNextAsync(PlaybackStartTrigger.Automatic); await Loaded("episode-2");
        Check(service.IsStillWatchingGated,"Automatic successor reset the unattended streak.");
        Hint("episode-3"); var starts=wire.Starts;
        Call(service,"PublishCreditsEpisodeDetail",false); service.Mpv!.SendScriptMessage("completion-expire-credits"); await Task.Delay(150);
        Check(wire.Starts==starts && service.ContentId=="episode-2","Gated credits advanced through PlayerService.");
        await service.ContinuePlayingNextAsync(); await Loaded("episode-3");
        Check(!service.IsStillWatchingGated,"Viewer Play Now did not reset protection.");
        Hint("episode-4");
        await service.ContinuePlayingNextAsync(PlaybackStartTrigger.Automatic); await Loaded("episode-4");
        Check(service.IsStillWatchingGated,"An automatic successor did not count through the real service/manager.");
        service.SetPaused(true); Check(service.IsStillWatchingGated,"Internal pause was mistaken for viewer input.");
        service.RequestUserPauseToggle(); Check(!service.IsStillWatchingGated,"Viewer pause did not reset protection.");
        service.SetPaused(false); Hint("episode-5");
        await service.ContinuePlayingNextAsync(PlaybackStartTrigger.Automatic); await Loaded("episode-5");
        Hint("episode-6"); starts=wire.Starts;
        service.Mpv!.SetProperty("loop-file","no"); service.Mpv.Seek(29.8);
        await Until(()=>service.IsPostRollVideoEnded,"Actual native EOF never reached the ended screen.");
        Check(service.IsStillWatchingGated && Field(window,"_playingNextTimer")==null && wire.Starts==starts,"Gated native EOF started a countdown or successor.");
        // The 30-second fixture media opened its early post-roll before the hint existed; present the ended card again with its next episode.
        var shell=(FrameworkElement)window.Content; var note=(TextBlock)shell.FindName("PlayingNextStillWatchingNote");
        Call(window,"OnPostRollReturnRequested"); Call(window,"OnShowPlayingNextRequested",true);
        await Until(()=>((FrameworkElement)shell.FindName("PlayingNextEpisodePanel")).Visibility==Visibility.Visible && note.Visibility==Visibility.Visible && note.ActualHeight>0 &&
            note.Text=="Still watching? Auto-play paused after 1 episode.","Gated ended screen did not say why auto-play is waiting: "+note.Text);
        Check(Field(window,"_playingNextTimer")==null && ((FrameworkElement)shell.FindName("PlayingNextCountdownPanel")).Visibility==Visibility.Collapsed,"Gated ended screen showed a countdown beside its still-watching line.");
        await Capture(shell,"still-watching-held.png");
        await service.ContinuePlayingNextAsync(); await Loaded("episode-6");
        service.SetStillWatchingThreshold(0); Hint("episode-7");
        service.Mpv!.SetProperty("loop-file","no"); service.Mpv.Seek(29.8);
        await Until(()=>Field(window,"_playingNextTimer")!=null && service.IsPostRollVideoEnded,"Ungated native EOF did not start the real ended timer.");
        Check(note.Visibility==Visibility.Collapsed,"The still-watching line stayed up while the countdown ran.");
        var timer=Field(window,"_playingNextTimer");
        typeof(MainWindow).GetField("_playingNextRemaining",Flags)!.SetValue(window,1);
        Call(window,"PlayingNextTimer_Tick",timer,new object()); await Loaded("episode-7");
        starts=wire.Starts; Hint("episode-8"); Call(window,"PlayingNextTimer_Tick",timer,new object()); await Task.Delay(150);
        Check(wire.Starts==starts,"Old EOF callback double-advanced the successor.");
        service.SetWatchTogetherPlayback(true); starts=wire.Starts;
        await service.ContinuePlayingNextAsync(PlaybackStartTrigger.Automatic); await service.ContinuePlayingNextAsync();
        Check(wire.Starts==starts && !service.IsStillWatchingGated,"Watch Party advanced or counted locally.");
        service.SetWatchTogetherPlayback(false);
        wire.FailStart=true; await service.ContinuePlayingNextAsync(PlaybackStartTrigger.Automatic); wire.FailStart=false;
        Check(wire.Starts==starts+1 && !string.IsNullOrEmpty(service.ErrorMessage),"Failed automatic plan lost its production error or retried silently.");
        await service.PlayAsync("manual-recovery",fromStart:true); await Loaded("manual-recovery");
        service.SetStillWatchingThreshold(1);
        await service.StartShuffleAsync(new("library","7")); await Loaded("shuffle-1");
        Check(!service.IsStillWatchingGated,"Viewer shuffle start retained an unattended streak.");
        await service.ContinuePlayingNextAsync(PlaybackStartTrigger.Automatic); await Loaded("shuffle-2");
        Check(service.IsStillWatchingGated && wire.Advances==1,"Automatic shuffle pick did not count exactly once.");
        starts=wire.Starts; await service.ContinuePlayingNextAsync(PlaybackStartTrigger.Automatic);
        Check(wire.Starts==starts && wire.Advances==1,"Gated shuffle advanced on the server.");
        await service.ContinuePlayingNextAsync(); await Loaded("shuffle-3"); Check(!service.IsStillWatchingGated,"Manual shuffle advance did not reset protection.");
        wire.FailAdvance=true; await service.ContinuePlayingNextAsync(PlaybackStartTrigger.Automatic); wire.FailAdvance=false;
        Check(service.ContentId=="shuffle-3" && service.ErrorMessage?.Contains("shuffle")==true,"Failed shuffle did not retain current media and feedback.");
        await service.ContinuePlayingNextAsync(); await Loaded("shuffle-4");
        await VerifyRestoredShuffleCountdown(service, wire, window);

        // On Deck can leave a shuffle while its Pick Another request is still on the wire.
        var retiredSkip = wire.Skip = new PreparationGate();
        try
        {
            Call(window, "OnShowPlayingNextRequested", true);
            await Until(() => Field(window, "_playingNextTimer") != null, "Shuffle card did not reopen.");
            Call(window, "PlayingNextPickAnother_Click", window, null!);
            await retiredSkip.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var deck = new Button { Tag = new PlayingNextOnDeckItem { ContentId = "deck-1" } };
            Call(window, "PlayingNextOnDeck_Click", deck, null!);
            await Loaded("deck-1");
            Hint("deck-2");
            service.Mpv!.SetProperty("loop-file", "no");
            service.Mpv.Seek(29.8);
            await Until(() => service.IsPostRollVideoEnded && Field(window, "_playingNextTimer") != null &&
                Field(window, "_playingNextFinishedCountdown") is false,
                "A retired shuffle pick blocked the On Deck episode's autoplay countdown.");
            Check(!service.IsShufflePlayback && Field(window, "_pendingShufflePick") != null,
                "The skip did not remain outstanding through the unrelated episode's EOF.");
            typeof(MainWindow).GetField("_playingNextRemaining", Flags)!.SetValue(window, 1);
            Call(window, "PlayingNextTimer_Tick", Field(window, "_playingNextTimer"), new object());
            await Loaded("deck-2");
        }
        finally
        {
            retiredSkip.Release.TrySetResult();
            wire.Skip = null;
        }
        await Until(() => Field(window, "_pendingShufflePick") == null, "Retired pick did not settle.");
        await service.StartShuffleAsync(new("library", "7")); await Loaded("shuffle-4");
        wire.HoldAdvance=true; starts=wire.Starts;
        var held=service.ContinuePlayingNextAsync(PlaybackStartTrigger.Automatic);
        await wire.AdvanceEntered.Task.WaitAsync(TimeSpan.FromSeconds(4));
        await service.CloseAsync(); wire.AdvanceRelease.TrySetResult(); await held;
        Check(wire.Starts==starts && service.State==PlayerState.Idle,"Retired shuffle result started playback after close.");
        Check(wire.WatchQueries.Count>0 && wire.WatchQueries.All(q=>System.Text.RegularExpressions.Regex.IsMatch(q,@"[?&]backdrop_width=\d+")),"A real watch request omitted the display-sized backdrop query.");
        Program.Log("PASS: native manual/credits/EOF/default/off/gate/reset/failure/shuffle/retirement/WatchParty wiring with actual PlaybackManager HTTP plans and libmpv.");
    }

    private static async Task VerifyRestoredShuffleCountdown(PlayerService service, Wire wire, MainWindow window)
    {
        var preference = wire.AutoPlayReadRelease = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondSkip = new PreparationGate();
        try
        {
            Call(window, "OnPostRollReturnRequested");
            wire.AutoPlayReadEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Call(window, "OnShowPlayingNextRequested", true);
            await wire.AutoPlayReadEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            wire.AutoPlayReadEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
            wire.FailAdvance = true;
            Call(window, "PlayingNextPlayNow_Click", window, null!);
            await wire.AutoPlayReadEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            wire.FailAdvance = false;

            Call(window, "PlayingNextPickAnother_Click", window, null!);
            await Until(() => service.ShuffleNext?.ContentId == "shuffle-6" && Field(window, "_pendingShufflePick") == null,
                "The first pick did not replace the restored shuffle item.");
            wire.Skip = secondSkip;
            Call(window, "PlayingNextPickAnother_Click", window, null!);
            await secondSkip.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            preference.TrySetResult();
            await Until(() => Field(window, "_playingNextAutoPlayLoaded") is true, "Restored autoplay read did not settle.");
            Check(Field(window, "_playingNextTimer") == null, "Restored autoplay started a countdown during Pick Another.");
            secondSkip.Release.TrySetResult();
            await Until(() => service.ShuffleNext?.ContentId == "shuffle-5" && Field(window, "_playingNextTimer") != null,
                "Countdown did not resume after the second pick settled.");
        }
        finally
        {
            preference.TrySetResult();
            secondSkip.Release.TrySetResult();
            wire.AutoPlayReadEntered = wire.AutoPlayReadRelease = null;
            wire.FailAdvance = false;
            wire.Skip = null;
            Call(window, "OnPostRollReturnRequested");
        }
    }

    private static async Task VerifyEpisodeAirDates(PlayerService service, MainWindow window, FrameworkElement root)
    {
        const string date = "2026-11-20";
        await (Task)Call(service, "AutoDetectNextEpisodeAsync", CancellationToken.None)!;
        var navigation = ((EpisodeNavigationState)Field(service, "_episodeNavigation")!).Snapshot;
        Check(navigation.PreviousContentId == "previous-video" && navigation.Next?.ContentId == "next-video",
            "A folded current episode did not navigate to the previous and next playable rows.");
        Program.Log("PASS: playback navigation resolves a folded episode to its video's previous and next rows.");
        var mini = (SiloPlayer.Controls.MiniPlayerBar)root.FindName("MiniPlayerBarControl");
        // Activate the real mini player control for both watch response shapes.
        var numbered = new SiloPlayer.Core.Models.Playback.WatchDetailResponse
        {
            Title = "Numbered", SeriesTitle = "League", SeasonNumber = 1, EpisodeNumber = 5
        };
        Call(service, "SetTitleFromWatchDetail", numbered);
        mini.Activate();
        var miniLine = (TextBlock)mini.FindName("SubtitleText");
        Check(miniLine.Text.Contains("S1") && miniLine.Text.Contains("E5"), "Numbered mini-player subtitle changed.");
        mini.Deactivate();
        Call(service, "SetTitleFromWatchDetail", service.WatchDetail!);
        mini.Activate();
        Check(miniLine.Text == date + " •\u00a0Finishing episode", "Mini player did not receive the date from watch detail.");
        mini.Deactivate();

        var title = (TextBlock)root.FindName("PlayingNextTitleText");
        var overlay = (FrameworkElement)root.FindName("PlayingNextOverlay");
        var deck = (ItemsRepeater)root.FindName("PlayingNextOnDeckRepeater");
        service.SetNextEpisodeHint(service.ContentId!, "episode-2", "S1:E2 — Numbered next", "League",
            null, null, airDate: date, seasonNumber: 1, episodeNumber: 2);
        Call(window, "OnShowPlayingNextRequested", false);
        await Until(() => title.Text == "S1:E2 — Numbered next", "Playing Next changed the numbered heading.");
        await Until(() => deck.ItemsSource is IEnumerable<PlayingNextOnDeckItem> cards && cards.Count() == 2,
            "Playing Next did not show both On Deck cards.");
        var deckLines = ((IEnumerable<PlayingNextOnDeckItem>)deck.ItemsSource).Select(card => card.Subtitle).ToArray();
        Check(deckLines.SequenceEqual(new[] { date + " •\u00a0Dated deck", "S1:E5 · Numbered deck" }),
            "On Deck formatted the date or the old code incorrectly.");

        service.SetNextEpisodeHint(service.ContentId!, "episode-2", "S2026:E296 — Next game", "League",
            null, null, airDate: date, seasonNumber: 2026, episodeNumber: 296, episodeLabels: "air_date", episodeTitle: "Next game");
        Call(window, "OnShowPlayingNextRequested", false);
        await Until(() => title.Text == date + " •\u00a0Next game", "Playing Next did not replace the synthetic code.");
        Check(!((TextBlock)root.FindName("PlayingNextMetaText")).Text.Contains(date), "Playing Next repeated the air date in its runtime line.");
        await MediaParityNativeFixture.CaptureAsync(root, "episode-air-date-playing-next.png");
        Call(window, "OnPostRollReturnRequested");
        await Until(() => overlay.Visibility == Visibility.Collapsed, "Playing Next did not close.");

        await service.StartShuffleAsync(new("library", "7"));
        await Until(() => service.ContentId == "shuffle-1" && !service.IsLoading, "Shuffle current episode did not load.");
        Call(window, "OnShowPlayingNextRequested", false);
        await Until(() => title.Text == date + " •\u00a0Next shuffle episode", "Shuffle did not prefer the explicit air_date over release_date.");
        Program.Log("PASS: mini player, Playing Next, two On Deck formats, and dated Shuffle post-roll.");
    }

    private static async Task VerifyCover(PlayerService service)
    {
        var mpv=service.Mpv!;
        Call(SiloPlayer.App.MainWindowInstance!,"OnPostRollReturnRequested"); await Task.Delay(100);
        ((MpvVideoWindow)Field(service,"_videoWindow")!).MatchParentPosition();
        mpv.SetProperty("pause","yes"); mpv.SendScriptMessage("osc-set-post-roll","false"); mpv.SendScriptMessage("osc-set-visibility","true"); mpv.SendScriptMessage("osc-set-loading","true");
        var type=typeof(PlayerService).GetNestedType("LoadingCoverOwner",BindingFlags.NonPublic)!;
        var owner=Activator.CreateInstance(type,Flags|BindingFlags.Public,null,new object[]{"fixture-cover",service.ContentId!,new CancellationTokenSource()},null)!;
        typeof(PlayerService).GetField("_loadingCover",Flags)!.SetValue(service,owner);
        GetWindowRect(((MpvVideoWindow)Field(service,"_videoWindow")!).Hwnd,out var coverBounds);
        type.GetField("FrameWidth")!.SetValue(owner,coverBounds.Right-coverBounds.Left); type.GetField("FrameHeight")!.SetValue(owner,coverBounds.Bottom-coverBounds.Top);
        var publish=typeof(PlayerService).GetMethod("PublishLoadingCoverAsync",Flags)!;
        Task Publish(byte[] pixels,bool fade)
        {
            object?[] args=publish.GetParameters().Length==7 ? [owner,pixels,160,90,640,CancellationToken.None,fade] : [owner,pixels,160,90,640,CancellationToken.None];
            return (Task)publish.Invoke(service,args)!;
        }
        var placeholder=new byte[160*90*4]; var target=new byte[placeholder.Length];
        for(var i=0;i<160*90;i++) { placeholder[i*4+2]=100; placeholder[i*4+3]=255; target[i*4]=240;target[i*4+3]=255; }
        await Publish(placeholder,false); await Task.Delay(80);
        var clock=Stopwatch.StartNew(); var fadeTask=Publish(target,true);
        await Task.Delay(180); await Shot("cover-fade-mid.png");
        await fadeTask; clock.Stop(); await Task.Delay(80); await Shot("cover-fade-final.png");
        var probe=await QueryOsc(mpv); Check(probe.GetProperty("cover").GetBoolean(),"Actual OSC did not display the host cover.");
        var mid=await ReadPixel("cover-fade-mid.png"); var final=await ReadPixel("cover-fade-final.png");
        Check(final.B>35 && final.R<5 && mid.R>final.R && mid.B<final.B,"Native cover pixels did not interpolate from the placeholder into the image.");
        Check(clock.ElapsedMilliseconds>=480,"OSC image swapped immediately instead of fading over 500ms.");
        var files=(System.Collections.ICollection)type.GetField("Files")!.GetValue(owner)!;
        Check(files.Count==2,"Cover retained an unbounded sequence of bitmap files.");
        var frames=type.GetField("PublishedFrames"); Check(frames!=null && (int)frames.GetValue(owner)!>=5,"Host did not publish intermediate fade frames.");
        Call(service,"RetireLoadingCover"); await Task.Delay(150);
        Check(type.GetField("Pixels")!.GetValue(owner)==null && type.GetField("Composed")!.GetValue(owner)==null,"Retired cover retained full-size buffers.");
        mpv.SendScriptMessage("osc-set-loading","false"); await Shot("cover-retired.png");
        Program.Log("PASS: actual host/OSC 500ms cover fade, two reusable raw files, intermediate native image and retired buffers.");
        async Task<(byte R,byte B)> ReadPixel(string name)
        {
            var file=await Windows.Storage.StorageFile.GetFileFromPathAsync(Path.Combine(Program.ResultDirectory,name));
            using var stream=await file.OpenReadAsync(); var decoder=await Windows.Graphics.Imaging.BitmapDecoder.CreateAsync(stream);
            var pixels=(await decoder.GetPixelDataAsync(Windows.Graphics.Imaging.BitmapPixelFormat.Bgra8,Windows.Graphics.Imaging.BitmapAlphaMode.Ignore,new(),Windows.Graphics.Imaging.ExifOrientationMode.IgnoreExifOrientation,Windows.Graphics.Imaging.ColorManagementMode.DoNotColorManage)).DetachPixelData();
            var i=((int)(decoder.PixelHeight/4)*(int)decoder.PixelWidth+(int)decoder.PixelWidth/4)*4; return(pixels[i+2],pixels[i]);
        }
        async Task Shot(string name)
        {
            var command=typeof(MpvPlayer).GetMethod("Command",Flags)!;
            Check(command.Invoke(mpv,[(object)new[]{"screenshot-to-file",Path.Combine(Program.ResultDirectory,name),"window"}]) is true,"Native cover screenshot failed."); await Task.Delay(20);
        }
    }

    private static async Task Capture(FrameworkElement element,string name,PlayerService? service=null)
    {
        var bitmap=new Microsoft.UI.Xaml.Media.Imaging.RenderTargetBitmap(); await bitmap.RenderAsync(element);
        var buffer=await bitmap.GetPixelsAsync();
        var pixels=buffer.ToArray();
        if(service!=null) await CompositeVideo(element,bitmap.PixelWidth,bitmap.PixelHeight,pixels,service,name);
        using var output=File.Create(Path.Combine(Program.ResultDirectory,name));
        using var random=output.AsRandomAccessStream();
        var encoder=await Windows.Graphics.Imaging.BitmapEncoder.CreateAsync(Windows.Graphics.Imaging.BitmapEncoder.PngEncoderId,random);
        encoder.SetPixelData(Windows.Graphics.Imaging.BitmapPixelFormat.Bgra8,Windows.Graphics.Imaging.BitmapAlphaMode.Premultiplied,(uint)bitmap.PixelWidth,(uint)bitmap.PixelHeight,96,96,pixels); await encoder.FlushAsync();
    }
    private static async Task Until(Func<bool> predicate,string message) { var until=DateTime.UtcNow.AddSeconds(12); while(!predicate()&&DateTime.UtcNow<until) await Task.Delay(40); Check(predicate(),message); }
    private static void Check(bool value,string message) { if(!value) throw new InvalidOperationException(message); }
    private static object? Field(object target,string name)=>target.GetType().GetField(name,Flags)!.GetValue(target);
    private static object? Call(object target,string name,params object?[] args)=>target.GetType().GetMethod(name,Flags)!.Invoke(target,args);
    [StructLayout(LayoutKind.Sequential)] private struct Rect { public int Left,Top,Right,Bottom; }
    [StructLayout(LayoutKind.Sequential)] private struct Point { public int X,Y; }
    [DllImport("user32.dll")] private static extern bool GetWindowRect(nint hwnd,out Rect rect);
    [DllImport("user32.dll")] private static extern bool ClientToScreen(nint hwnd,ref Point point);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(nint hwnd);
    private static async Task VerifyNextUpOffAsync(PlayerService service, MainWindow window, Wire wire, FrameworkElement root)
    {
        var mpv = service.Mpv!;
        var overlay = (FrameworkElement)root.FindName("PlayingNextOverlay");
        var starts = wire.Starts;
        void Changed() => Call(service, "ReceivePlaybackSettingChange", "user_settings", "user_settings.changed",
            JsonSerializer.SerializeToElement(new { key = "playback.next_up_enabled", profile_id = "fixture" }));
        async Task CancelPlayAsync()
        {
            var priorPlay = (long)Field(service, "_playRequestGeneration")!;
            var gate = (SemaphoreSlim)Field(service, "_playRequestGate")!;
            using var stop = new CancellationTokenSource();
            await gate.WaitAsync();
            try
            {
                var pending = service.PlayAsync("episode-2", cancellationToken: stop.Token);
                await Until(() => (long)Field(service, "_playRequestGeneration")! > priorPlay, "Play did not reserve its turn.");
                stop.Cancel();
                try { await pending; } catch (OperationCanceledException) { }
            }
            finally { gate.Release(); }
            Check((long)Field(service, "_playRequestGeneration")! > priorPlay && wire.Starts == starts,
                "Canceled play did not retire just the play reservation.");
        }
        void QueueLegacyQuality()
        {
            Call(service, "OnScriptMessage", (object)new[] { "silo-quality-select", "720p" });
            Check(service.IsSwitchingContent && Field(service, "_qualitySwitchActive") is true,
                "Legacy OSC did not claim quality before dispatch.");
        }
        async Task SwitchBitmapSubtitleAsync(int index = 0)
        {
            var manager = (PlaybackManager)Field(service, "_playbackManager")!;
            var session = manager.CurrentSession!;
            var bitmap = new SiloPlayer.Core.Models.Playback.SubtitleTrackInfo
            {
                MediaFileId = session.MediaFileId, Index = index, TrackId = "fixture-bitmap",
                Source = "embedded", Codec = "dvdsub", Language = "en"
            };
            lock (manager.SubtitleInventorySyncRoot) session.SubtitleUrls.Add(bitmap);
            try { await service.SetSubtitleTrackAndPersistAsync(1, bitmap.Language, bitmap); }
            finally { lock (manager.SubtitleInventorySyncRoot) session.SubtitleUrls.Remove(bitmap); }
        }
        async Task VerifyDeferredSubtitleOffSaveAsync(bool cancelPlay)
        {
            // Queue ahead of the bitmap worker so Off arrives while it drains the seek.
            var gate = (SemaphoreSlim)Field(service, "_transportRestartGate")!;
            var seekDrained = gate.WaitAsync(TimeSpan.FromSeconds(5));
            wire.ReplanEntered = false;
            var bitmapSwitch = SwitchBitmapSubtitleAsync();
            Check(await seekDrained, "Bitmap switch did not drain the seek.");
            var save = new PreparationGate();
            var saves = wire.CompletedSubtitleSaves;
            try
            {
                await service.SetSubtitleTrackAndPersistAsync(0, null, null);
                Check(Field(service, "_pendingSubtitlePreferenceIndex") is -1,
                    "Subtitle Off was not deferred during seek drain.");
                wire.SubtitleSave = save;
            }
            finally { gate.Release(); }
            try
            {
                await save.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Check(!wire.ReplanEntered && !service.IsSwitchingContent && !bitmapSwitch.IsCompleted,
                    "The drain-only switch did not release busy before saving Off.");
                if (cancelPlay) await CancelPlayAsync();
                else
                {
                    await Task.Yield(); // Allow the queued natural completion to run while the PUT is held.
                    Check(service.State == PlayerState.Expanded && Field(service, "_closing") is false && !bitmapSwitch.IsCompleted,
                        "Expanded Off closed playback before the deferred subtitle save finished.");
                }
            }
            finally { save.Release.TrySetResult(); wire.SubtitleSave = null; }
            await bitmapSwitch;
            Check(wire.CompletedSubtitleSaves == saves + 1, "The deferred subtitle Off write did not complete exactly once.");
        }
        int Lead() => (int)Field(service, "_nextUpPromptSeconds")!;
        await Until(() => Lead() == -2, "Off did not resolve for the initial file.");
        var beforeAudio = (long)Field(service, "_playbackFileGeneration")!;
        wire.AcceptReplan = wire.NextUpUnavailable = true;
        wire.ReplanRelease = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var acceptedAudio = service.SwitchAudioTrackAsync(0);
        try
        {
            await Until(() => wire.ReplanEntered, "Audio replan did not start.");
            await CancelPlayAsync();
        }
        finally { wire.ReplanRelease.TrySetResult(); }
        await acceptedAudio;
        await Until(() => (long)Field(service, "_playbackFileGeneration")! > beforeAudio &&
            !service.IsLoading && !service.IsSwitchingContent && Lead() == -2,
            "An accepted audio switch lost Off or stayed busy after a canceled play.");
        wire.ReplanRelease = null;
        wire.ReplanEntered = wire.NextUpReadEntered = false;
        Program.Log("PASS: an accepted audio replan survives an abandoned play and retains Off.");
        var initialFile = (long)Field(service, "_playbackFileGeneration")!;
        wire.AcceptReplan = wire.NextUpUnavailable = true;
        wire.NextUpReadRelease = new(TaskCreationOptions.RunContinuationsAsynchronously);
        wire.ReplanRelease = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var acceptedQuality = service.SelectQualityAsync("480p");
        try
        {
            await Until(() => wire.ReplanEntered, "Quality replan did not start.");
            await CancelPlayAsync();
        }
        finally { wire.ReplanRelease.TrySetResult(); }
        await acceptedQuality;
        wire.ReplanRelease = null;
        wire.ReplanEntered = false;
        await Until(() => (long)Field(service, "_playbackFileGeneration")! > initialFile && !service.IsLoading &&
            !service.IsSwitchingContent && Field(service, "_qualitySwitchActive") is false &&
            wire.NextUpReadEntered && Lead() == -1, "Quality reload did not start a fresh settings read.");
        wire.NextUpReadRelease.TrySetResult();
        await Until(() => Lead() == -2 && (bool)Field(service, "_transportHasFirstOutput")!,
            "Failed settings reads after a successful quality reload replaced Off.");
        wire.NextUpReadRelease = null;
        wire.AcceptReplan = wire.NextUpUnavailable = wire.NextUpReadEntered = false;
        service.SetNextEpisodeHint(service.ContentId!, "episode-2", "Next", "Synthetic Show", null, null, seasonNumber: 1, episodeNumber: 2);
        await service.ContinuePlayingNextAsync(PlaybackStartTrigger.Automatic);
        Check(service.ContentId == "episode-1" && wire.Starts == starts && !service.CanAdvanceAutomatically,
            "Off allowed an automatic credits advance.");
        wire.NextUpEnabled = true;
        wire.NextUpSeconds = 30;
        Changed();
        await Until(() => Lead() == 30 && overlay.Visibility == Visibility.Visible, "Turning Next Up on did not restore the early card.");
        wire.NextUpEnabled = false;
        Changed();
        await Until(() => Lead() == -2 && overlay.Visibility == Visibility.Collapsed && !service.IsPostRollActive,
            "Off did not dismiss the early card.");
        Check(service.State != PlayerState.Idle && wire.Starts == starts, "Off interrupted ongoing playback.");
        Program.Log("PASS: Off blocks automatic advance, re-enabling opens the early card, and a live Off dismisses it.");

        // Deliver an ordinary EOF sample only after a local seek has retired its identity.
        var sampled = Call(service, "TryClaimMpvEndSignal", "eof-reached", null);
        Check(sampled != null, "Ordinary EOF was not claimed.");
        service.SeekTo(5);
        Call(service, "ProcessClaimedMpvEnd", sampled, 30d, 30d);
        await Task.Yield();
        Check(service.State == PlayerState.Expanded && Field(service, "_closing") is false && !service.IsPostRollActive,
            "A sampled EOF closed playback after a local seek.");

        // Reserve the replacement on the same UI turn, before the OSC callback.
        QueueLegacyQuality();
        await CancelPlayAsync();
        await Until(() => !service.IsSwitchingContent && !service.IsLoading && Field(service, "_qualitySwitchActive") is false,
            "Canceled play stranded the queued OSC quality claim.");

        var video = (MpvVideoWindow)Field(service, "_videoWindow")!;
        foreach (var mode in new[] { PlayerState.Minimized, PlayerState.PictureInPicture })
        {
            var mini = mode == PlayerState.Minimized;
            if (mini) service.Minimize(); else service.EnterPictureInPicture();
            GetWindowRect(video.Hwnd, out var original);
            bool Restored() => service.State == mode && IsWindowVisible(video.Hwnd) &&
                (mini ? GetWindowRect(video.Hwnd, out var rect) && rect.Equals(original) : (bool)Field(video, "_isPictureInPicture")!);
            async Task OpenEarly()
            {
                wire.NextUpEnabled = true;
                Changed();
                await Until(() => overlay.Visibility == Visibility.Visible && service.IsPostRollActive, $"{mode}: no early card.");
            }
            async Task TurnOff()
            {
                wire.NextUpEnabled = false;
                Changed();
                await Until(() => Lead() == -2 && overlay.Visibility == Visibility.Collapsed && !service.IsPostRollActive && Restored(),
                    $"{mode}: Off did not restore the native surface.");
            }
            await OpenEarly();
            await TurnOff();
            var planField = typeof(PlayerService).GetField("_activeTransportPlan", Flags)!;
            var direct = planField.GetValue(service);
            async Task VerifyPreviewReloadAsync(bool accept, bool twice = false)
            {
                await OpenEarly();
                var file = (long)Field(service, "_playbackFileGeneration")!;
                wire.AcceptReplan = accept;
                wire.ReplanRelease = new(TaskCreationOptions.RunContinuationsAsynchronously);
                try
                {
                    Task? change = null;
                    if (mini)
                    {
                        planField.SetValue(service, PlaybackTransportPlanner.Plan("remux", "/video.y4m"));
                        // The held HTTP continuation must not need the dispatcher
                        // whose UI callbacks we deliberately delay below.
                        if (twice) await Task.Run(() => service.SeekTo(5));
                        else service.SeekTo(5);
                    }
                    else change = (Task)Call(service, "SwitchQualityTierAsync", accept ? "480p" : "720p", null, null)!;
                    await Until(() => wire.ReplanEntered, $"{mode}: preview replan did not start.");
                    wire.NextUpEnabled = false;
                    Changed();
                    await Until(() => Lead() == -2, $"{mode}: Off did not resolve during preview replan.");
                    await Task.Yield();
                    if (twice)
                    {
                        // Keep this dispatcher turn until both native FILE_LOADED
                        // callbacks have posted their surface reconciliation.
                        using var loaded = new AutoResetEvent(false);
                        void Loaded() => loaded.Set();
                        mpv.FileLoaded += Loaded;
                        try
                        {
                            wire.ReplanRelease.TrySetResult();
                            Check(loaded.WaitOne(TimeSpan.FromSeconds(5)), "First preview reload did not finish.");
                            var first = Field(service, "_nativeOutputOwner");
                            planField.SetValue(service, PlaybackTransportPlanner.Plan("remux", "/video.y4m"));
                            service.SeekTo(6);
                            Check(loaded.WaitOne(TimeSpan.FromSeconds(5)) && !ReferenceEquals(first, Field(service, "_nativeOutputOwner")) &&
                                !service.IsPostRollActive && overlay.Visibility == Visibility.Visible,
                                "Second reload did not replace the output before UI dismissal.");
                        }
                        finally { mpv.FileLoaded -= Loaded; }
                    }
                    else wire.ReplanRelease.TrySetResult();
                    if (change != null) await change;
                    await Until(() => !service.IsSwitchingContent && !service.IsLoading && Lead() == -2 && Restored() &&
                        !service.IsPostRollActive && overlay.Visibility == Visibility.Collapsed && Field(service, "_playingNextShown") is false,
                        $"{mode}: preview replan (accepted={accept}) stranded Off.");
                    Check(((long)Field(service, "_playbackFileGeneration")! > file) == accept, "Unexpected preview reload outcome.");
                }
                finally
                {
                    wire.ReplanRelease.TrySetResult();
                    wire.ReplanRelease = null;
                    wire.ReplanEntered = wire.AcceptReplan = false;
                    planField.SetValue(service, direct);
                }
            }
            await VerifyPreviewReloadAsync(accept: false);
            await VerifyPreviewReloadAsync(accept: true);
            if (mini) await VerifyPreviewReloadAsync(accept: true, twice: true);
            await OpenEarly();
            Call(service, "ReturnFromPostRollPreview");
            await Until(() => overlay.Visibility == Visibility.Collapsed && Restored(), $"{mode}: preview return failed.");

            // Fail the live read and all retries on revisions 32 and 33. Resolve
            // while a quality/audio request owns the unchanged file at true EOF.
            wire.LegacyNextUp = mini;
            wire.NextUpReadEntered = false;
            wire.NextUpReadRelease = new(TaskCreationOptions.RunContinuationsAsynchronously);
            wire.NextUpUnavailable = true;
            Call(service, "RefreshNextUpAfterReconnect");
            await Until(() => Lead() == -1 && wire.NextUpReadEntered, $"{mode}: settings read did not start.");
            mpv.SetProperty("loop-file", "no");
            mpv.Seek(29.8);
            await Until(() => Field(service, "_pendingEpisodeEnd") != null, $"{mode}: EOF was not held.");
            wire.ReplanRelease = new(TaskCreationOptions.RunContinuationsAsynchronously);
            var switching = mini ? (Task)Call(service, "SwitchQualityTierAsync", "720p", null, null)! : service.SwitchAudioTrackAsync(1);
            await Until(() => wire.ReplanEntered, $"{mode}: replan did not start.");
            wire.NextUpReadRelease.TrySetResult();
            await Until(() => Lead() == 30, $"{mode}: failed reads did not use the default.");
            Check(Field(service, "_pendingEpisodeEnd") != null && overlay.Visibility == Visibility.Collapsed, $"{mode}: busy switch lost EOF.");
            wire.ReplanRelease.TrySetResult();
            await switching;
            await Until(() => service.IsPostRollActive && overlay.Visibility == Visibility.Visible && !IsWindowVisible(video.Hwnd),
                $"{mode}: rejected switch did not restore the ended card.");
            wire.ReplanRelease = wire.NextUpReadRelease = null;
            wire.ReplanEntered = wire.NextUpReadEntered = wire.LegacyNextUp = wire.NextUpUnavailable = false;
            Call(service, "RefreshNextUpAfterReconnect");
            await Until(() => Lead() == 30, "Modern settings did not reload.");
            await TurnOff();
            Check(mpv.IsPaused && wire.Starts == starts, $"{mode}: ended Off did not leave paused video.");

            // Reverse the ordering: claim the still-playing file before it reaches EOF.
            service.SeekTo(5);
            mpv.Play();
            await Until(() => mpv.Position < 15 && !mpv.IsPaused, $"{mode}: could not leave EOF.");
            if (mini)
            {
                wire.NextUpUnavailable = true;
                Call(service, "RefreshNextUpAfterReconnect");
                Check(Lead() == -1 && wire.AutoPlay, "Reconnect did not refresh confirmed Off with autoplay enabled.");
                await Until(() => Lead() == -2, "Failed reconnect reads replaced Off.");
                wire.NextUpUnavailable = false;
            }
            else
            {
                wire.NextUpEnabled = true;
                wire.NextUpSeconds = 0;
                Changed();
                await Until(() => Lead() == 0, "At end did not load before the audio switch.");
            }
            var seek = (long)Field(service, "_episodeSeek")!;
            wire.ReplanRelease = new(TaskCreationOptions.RunContinuationsAsynchronously);
            switching = mini ? (Task)Call(service, "SwitchQualityTierAsync", "720p", null, null)! : service.SwitchAudioTrackAsync(1);
            await Until(() => wire.ReplanEntered, $"{mode}: switch did not claim the playing file.");
            mpv.Seek(29.8);
            await Until(() => mpv.GetPropertyFlag("eof-reached") == true && mpv.IsPaused, $"{mode}: no EOF during switch.");
            Check(!service.IsPostRollActive && (long)Field(service, "_episodeSeek")! == seek, $"{mode}: EOF escaped the claim.");
            if (mini)
            {
                await Until(() => Field(service, "_suppressedEpisodeEnd") != null, "Quality did not hold EOF.");
                await CancelPlayAsync();
            }
            wire.ReplanRelease.TrySetResult();
            await switching;
            Check(!service.IsSwitchingContent && !service.IsLoading && Field(service, "_qualitySwitchActive") is false,
                $"{mode}: rejected switch left playback busy.");
            wire.ReplanEntered = false;
            wire.ReplanRelease = null;
            if (mini)
            {
                await Until(() => (long)Field(service, "_episodeSeek")! > seek, "Rejected quality switch lost the Off boundary.");
                Check(Restored() && !service.CanAdvanceAutomatically && !service.IsPostRollActive &&
                    Field(window, "_playingNextTimer") == null && wire.Starts == starts, "Failed reconnect allowed Next Up at EOF.");
            }
            else
            {
                await Until(() => service.IsPostRollVideoEnded && overlay.Visibility == Visibility.Visible,
                    "Rejected audio switch lost the ended card.");
                // Use the remux seek path on the fixture's unchanged native file.
                var transport = typeof(PlayerService).GetField("_activeTransportPlan", Flags)!;
                var originalPlan = transport.GetValue(service);
                async Task VerifyQueuedOffAsync(bool supersedeWithAudio, bool cancelDuringAudio = false)
                {
                    wire.ReplanEntered = false;
                    wire.ReplanRelease = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    service.SeekTo(5);
                    await Until(() => wire.ReplanEntered, "Remux seek did not start.");
                    wire.NextUpEnabled = false;
                    Changed();
                    await Until(() => Lead() == -2 && Field(service, "_pendingEpisodeEnd") != null, "Off did not queue during seek.");
                    Task? audioSwitch = null;
                    if (supersedeWithAudio)
                    {
                        var pendingSeek = ((CancellationTokenSource)Field(service, "_seekRestartCts")!).Token;
                        if (!cancelDuringAudio) await CancelPlayAsync();
                        wire.ReplanEntered = false;
                        audioSwitch = service.SwitchAudioTrackAsync(1);
                        await Until(() => pendingSeek.IsCancellationRequested && wire.ReplanEntered,
                            "Audio did not supersede the seek holding live Off.");
                        if (cancelDuringAudio) await CancelPlayAsync();
                        Check(service.IsSwitchingContent && service.IsLoading && service.IsPostRollActive,
                            "Live Off escaped the pending audio switch.");
                    }
                    wire.ReplanRelease.TrySetResult();
                    if (audioSwitch != null) await audioSwitch;
                    await Until(() => !service.IsSwitchingContent && !service.IsLoading && Restored() &&
                        !service.IsPostRollActive && overlay.Visibility == Visibility.Collapsed &&
                        Field(service, "_pendingEpisodeEnd") == null, "Refused replan stranded the ended card after live Off.");
                    Check(mpv.IsPaused && wire.Starts == starts, "Refused replan with Off started playback.");
                }
                try
                {
                    transport.SetValue(service, PlaybackTransportPlanner.Plan("remux", "/video.y4m"));
                    await VerifyQueuedOffAsync(supersedeWithAudio: false);

                    // This time the remux seek starts before the outgoing stream ends.
                    foreach (var timing in new[] { "single", "before claim", "after claim", "ordinary claim", "OSC drain", "after claim then audio",
                        "OSC after refusal", "OSC after submission", "OSC during queued seek", "seek overtakes OSC",
                        "after claim then subtitle", "subtitle then Off", "queued card", "queued card then canceled play",
                        "single then canceled play", "single then canceled play then seek", "canceled play then audio",
                        "canceled play then subtitle", "queued Off then canceled play then audio", "queued Off then audio then canceled play",
                        "deferred subtitle Off save", "during play drain", "during bitmap", "bitmap preempt", "held live Off" })
                    {
                        var queuedCard = timing is "queued card" or "queued card then canceled play";
                        var queuedOff = timing is "queued Off then canceled play then audio" or "queued Off then audio then canceled play";
                        mpv.Seek(5);
                        mpv.Play();
                        await Until(() => mpv.Position < 15 && !mpv.IsPaused, "Could not resume before the remux seek.");
                        wire.NextUpEnabled = true;
                        Changed();
                        await Until(() => Lead() == 0, "At end did not load before the remux seek.");
                        wire.ReplanEntered = false;
                        wire.ReplanRelease = new(TaskCreationOptions.RunContinuationsAsynchronously);
                        var queuedSeek = timing is "OSC during queued seek" or "seek overtakes OSC";
                        wire.HoldCanceledReplan = queuedSeek || timing is "during play drain" or "OSC drain";
                        // The overtaking case holds the dispatcher until the second request starts.
                        if (timing == "seek overtakes OSC") await Task.Run(() => service.SeekTo(10));
                        else service.SeekTo(10);
                        await Until(() => wire.ReplanEntered, "Playing remux seek did not start.");
                        if (timing == "OSC drain")
                        {
                            var seekToken = ((CancellationTokenSource)Field(service, "_seekRestartCts")!).Token;
                            QueueLegacyQuality();
                            await Until(() => seekToken.IsCancellationRequested, "OSC did not drain the seek.");
                            await CancelPlayAsync();
                            wire.HoldCanceledReplan = false;
                        }
                        mpv.Seek(29.8);
                        await Until(() => mpv.GetPropertyFlag("eof-reached") && mpv.IsPaused &&
                            Field(service, "_suppressedEpisodeEnd") != null, "No native EOF during the remux seek.");
                        if (queuedSeek)
                        {
                            var first = ((CancellationTokenSource)Field(service, "_seekRestartCts")!).Token;
                            var delayed = wire.ReplanRelease!;
                            wire.ReplanEntered = wire.HoldCanceledReplan = false;
                            wire.ReplanRelease = new(TaskCreationOptions.RunContinuationsAsynchronously);
                            try
                            {
                                service.SeekTo(15);
                                Check(first.IsCancellationRequested && !wire.ReplanEntered, "Second seek did not wait for the gate.");
                                QueueLegacyQuality();
                                if (timing == "OSC during queued seek")
                                {
                                    await CancelPlayAsync();
                                    await Until(() => !service.IsQualitySwitchActive, "Canceled OSC dispatch did not retire.");
                                    Check(service.IsSwitchingContent && service.IsLoading && Field(service, "_suppressedEpisodeEnd") != null,
                                        "OSC released the waiting seek's busy flags or EOF.");
                                }
                                else
                                {
                                    delayed.TrySetResult();
                                    Check(SpinWait.SpinUntil(() => Volatile.Read(ref wire.ReplanEntered), TimeSpan.FromSeconds(5)) &&
                                        !service.IsQualitySwitchActive, "Second seek did not retire the queued quality claim.");
                                }
                            }
                            finally { delayed.TrySetResult(); }
                            await Until(() => wire.ReplanEntered, "The queued seek never reached replan.");
                            await Task.Yield();
                            Check(service.IsSwitchingContent && service.IsLoading && !service.IsQualitySwitchActive,
                                "Stale OSC dispatch displaced the second seek.");
                        }
                        else if (timing == "during play drain")
                        {
                            var token = ((CancellationTokenSource)Field(service, "_seekRestartCts")!).Token;
                            using var cancel = new CancellationTokenSource();
                            var replacement = service.PlayAsync("episode-2", cancellationToken: cancel.Token);
                            await Until(() => token.IsCancellationRequested && Field(service, "_playDrainPending") is true,
                                "Replacement did not enter the seek drain.");
                            cancel.Cancel();
                            try { await replacement; } catch (OperationCanceledException) { }
                            wire.HoldCanceledReplan = false;
                            Check(!service.IsSwitchingContent && !service.IsLoading && wire.Starts == starts,
                                "Abandoned play left the seek busy or replaced its input.");
                        }
                        else if (!queuedOff && timing is not ("single" or "OSC drain" or "OSC after refusal" or "OSC after submission" or
                            "single then canceled play" or "deferred subtitle Off save" or "held live Off"))
                        {
                            var first = ((CancellationTokenSource)Field(service, "_seekRestartCts")!).Token;
                            object? claimed = null;
                            if (timing == "single then canceled play then seek")
                            {
                                await CancelPlayAsync();
                                Check(!first.IsCancellationRequested && Field(service, "_suppressedEpisodeEnd") != null,
                                    "Canceled play lost the first seek's unclaimed EOF.");
                            }
                            else if (timing == "ordinary claim")
                            {
                                Call(service, "SetSwitchingContent", false);
                                claimed = Call(service, "TryClaimMpvEndSignal", "eof-reached", null);
                                Check(claimed != null, "Could not claim ordinary EOF before the racing seek.");
                            }
                            else if (timing != "before claim")
                            {
                                // Step through the first refusal's release and claim.
                                Call(service, "SetSwitchingContent", false);
                                claimed = Field(service, "_suppressedEpisodeEnd")!;
                                Check(claimed != null && ReferenceEquals(Call(service, "TryClaimMpvEndSignal", "eof-reached", claimed), claimed) &&
                                    Field(service, "_suppressedEpisodeEnd") == null && ReferenceEquals(claimed, Field(service, "_interruptedEpisodeEnd")),
                                    "Recovery did not retain the claimed EOF for a racing seek.");
                                // Stay on the UI thread until SeekTo takes ownership, so
                                // the posted presentation cannot run before the seek.
                                if (queuedCard) Call(service, "HandleSeriesEnd", claimed);
                            }
                            wire.ReplanEntered = false;
                            wire.ReplanRelease = new(TaskCreationOptions.RunContinuationsAsynchronously);
                            service.SeekTo(15);
                            await Until(() => first.IsCancellationRequested && wire.ReplanEntered,
                                "The second remux seek did not cancel and replace the first.");
                            if (timing == "ordinary claim") Call(service, "ProcessClaimedMpvEnd", claimed, 30d, 30d);
                            else if (queuedCard) await Task.Yield();
                            else if (claimed != null) Call(service, "HandleSeriesEnd", claimed);
                            else Check(Field(service, "_suppressedEpisodeEnd") != null,
                                $"{timing}: the second seek lost the unclaimed EOF.");
                        }
                        if (timing is "single then canceled play" or "queued card then canceled play" or
                            "canceled play then audio" or "canceled play then subtitle")
                        {
                            await CancelPlayAsync();
                            Check(Field(service, "_seekRestartCts") is CancellationTokenSource { IsCancellationRequested: false },
                                "Canceled play did not leave the remux seek in progress.");
                            if (timing == "single then canceled play")
                                Check(Field(service, "_suppressedEpisodeEnd") != null, "Canceled play lost the unclaimed EOF.");
                        }
                        Task? successor = null;
                        var switchAudio = timing is "after claim then audio" or "canceled play then audio";
                        if (switchAudio || timing is "after claim then subtitle" or "canceled play then subtitle" or "subtitle then Off" or "during bitmap" or "bitmap preempt")
                        {
                            var second = ((CancellationTokenSource)Field(service, "_seekRestartCts")!).Token;
                            wire.ReplanEntered = false;
                            wire.ReplanRelease = new(TaskCreationOptions.RunContinuationsAsynchronously);
                            successor = switchAudio ? service.SwitchAudioTrackAsync(1) : SwitchBitmapSubtitleAsync();
                            await Until(() => second.IsCancellationRequested && wire.ReplanEntered,
                                $"{timing}: the switch did not cancel the second seek.");
                            if (timing == "during bitmap") await CancelPlayAsync();
                            if (timing == "bitmap preempt")
                            {
                                var revision = (long)Field(service, "_playbackBusyRevision")!;
                                var preempt = (Task)Call(service, "SwitchQualityTierAsync", "720p", null, null)!;
                                Check(!preempt.IsCompleted && (long)Field(service, "_playbackBusyRevision")! > revision,
                                    "Quality did not claim busy while draining the bitmap replan.");
                                await CancelPlayAsync();
                                successor = Task.WhenAll(successor, preempt);
                            }
                            if (timing == "subtitle then Off")
                            {
                                await service.SetSubtitleTrackAndPersistAsync(0, null, null);
                                Check(Field(service, "_pendingSubtitlePreferenceIndex") is -1, "Subtitle Off was not deferred.");
                            }
                        }
                        if (timing != "during play drain")
                            Check(!service.IsPostRollActive && overlay.Visibility == Visibility.Collapsed && Field(window, "_playingNextTimer") == null,
                                $"{timing}: the ended card escaped the transport claim.");
                        if (timing == "deferred subtitle Off save")
                            await VerifyDeferredSubtitleOffSaveAsync(cancelPlay: true);
                        if (timing is "OSC after refusal" or "OSC after submission")
                        {
                            // Step the busy handoff while the HTTP gate keeps the seek CTS alive.
                            var submitted = timing == "OSC after submission";
                            if (submitted) Call(service, "BeginMpvLoadBusy");
                            else Check(Call(service, "ReleaseRefusedSeekBusy", Field(service, "_seekRestartGeneration")) is true,
                                "The refusing seek did not own busy.");
                            var revision = Field(service, "_mpvLoadBusyRevision");
                            QueueLegacyQuality();
                            await CancelPlayAsync();
                            await Until(() => !service.IsQualitySwitchActive, "Retired OSC dispatch kept quality busy.");
                            Check(service.IsSwitchingContent == submitted && service.IsLoading == submitted &&
                                Field(service, "_seekRestartCts") is CancellationTokenSource { IsCancellationRequested: false },
                                $"{timing}: OSC restored the wrong busy owner.");
                            if (submitted) Call(service, "CompleteMpvLoadBusy", revision);
                            Check(!service.IsSwitchingContent && !service.IsLoading, $"{timing}: completion lost its original revision.");
                        }
                        wire.ReplanRelease.TrySetResult();
                        if (successor != null) await successor;
                        await Until(() => service.IsPostRollVideoEnded && overlay.Visibility == Visibility.Visible,
                            $"{timing}: refused replan lost EOF.");
                        Check(!service.IsSwitchingContent && !service.IsLoading && mpv.IsPaused,
                            $"{timing}: recovery left the surviving input busy or unpaused.");
                        if (timing is "during bitmap" or "bitmap preempt")
                            Check(Field(service, "_pendingSubtitlePreferenceIndex") == null, "Rejected bitmap choice remained pending.");
                        if (queuedCard)
                        {
                            await Until(() => Field(window, "_playingNextTimer") != null, "Recovered card did not start its countdown.");
                            var timer = Field(window, "_playingNextTimer");
                            Call(service, "HandleSeriesEnd", Call(service, "CaptureEpisodeEnd", "duplicate EOF"));
                            await Task.Yield();
                            Check(ReferenceEquals(timer, Field(window, "_playingNextTimer")), "Duplicate EOF restarted the visible card.");
                        }
                        if (queuedOff)
                            await VerifyQueuedOffAsync(supersedeWithAudio: true, cancelDuringAudio: timing == "queued Off then audio then canceled play");
                        else if (timing == "held live Off")
                        {
                            wire.ReplanEntered = wire.NextUpReadEntered = false;
                            wire.ReplanRelease = new(TaskCreationOptions.RunContinuationsAsynchronously);
                            wire.NextUpReadRelease = new(TaskCreationOptions.RunContinuationsAsynchronously);
                            var change = service.SwitchAudioTrackAsync(1);
                            try
                            {
                                await Until(() => wire.ReplanEntered, "Audio did not claim the ended input.");
                                wire.NextUpEnabled = false;
                                Changed();
                                await Until(() => wire.NextUpReadEntered && Lead() == -1, "Live Off was not held.");
                                await CancelPlayAsync();
                                wire.NextUpReadEntered = false;
                                wire.ReplanRelease.TrySetResult();
                                await change;
                                await Until(() => wire.NextUpReadEntered, "Audio refusal did not restart the canceled read.");
                            }
                            finally
                            {
                                wire.ReplanRelease.TrySetResult();
                                wire.NextUpReadRelease.TrySetResult();
                                wire.NextUpReadRelease = null;
                            }
                            await Until(() => Lead() == -2 && !service.IsPostRollActive && Restored(),
                                "Recovered live Off left the ended card visible.");
                        }
                        else await TurnOff();
                    }
                }
                finally
                {
                    wire.ReplanRelease?.TrySetResult();
                    wire.ReplanRelease = null;
                    wire.ReplanEntered = false;
                    transport.SetValue(service, originalPlan);
                }
            }
            service.Expand();
            var consumed = (long)Field(service, "_episodeSeek")!;
            Check(mpv.GetPropertyFlag("eof-reached") && mpv.IsPaused, $"{mode}: expansion did not retain EOF.");
            wire.ReplanRelease = new(TaskCreationOptions.RunContinuationsAsynchronously);
            switching = mini ? service.SelectQualityAsync("720p") : service.SwitchAudioTrackAsync(1);
            await Until(() => wire.ReplanEntered, $"{mode}: expanded switch did not start.");
            wire.ReplanRelease.TrySetResult();
            await switching;
            await Task.Yield(); // Let any queued EOF close run before seeking away.
            Check(service.State == PlayerState.Expanded && mpv.IsPaused && !service.IsPostRollActive &&
                (long)Field(service, "_episodeSeek")! == consumed, $"{mode}: rejected switch replayed a consumed EOF.");
            wire.ReplanEntered = false;
            wire.ReplanRelease = null;
            service.SeekTo(5);
            mpv.Play();
            await Until(() => mpv.Position < 15 && !mpv.IsPaused, "Could not resume the fixture after EOF.");
        }

        wire.NextUpEnabled = true;
        wire.NextUpSeconds = 0;
        Changed();
        await Until(() => Lead() == 0, "At end did not re-enable Next Up.");
        var seekPlan = typeof(PlayerService).GetField("_activeTransportPlan", Flags)!;
        var priorPlan = seekPlan.GetValue(service);
        var beforeSeek = (long)Field(service, "_playbackFileGeneration")!;
        var endedDuringSeek = 0;
        void ObserveSeekEnd(bool ended) { if (ended) ++endedDuringSeek; }
        service.ShowPlayingNextRequested += ObserveSeekEnd;
        wire.ReplanEntered = false;
        wire.AcceptReplan = true;
        wire.ReplanRelease = new(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            seekPlan.SetValue(service, PlaybackTransportPlanner.Plan("remux", "/video.y4m"));
            service.SeekTo(10);
            await Until(() => wire.ReplanEntered, "Held successful seek did not start.");
            var seekToken = ((CancellationTokenSource)Field(service, "_seekRestartCts")!).Token;
            mpv.Seek(29.8);
            await Until(() => mpv.GetPropertyFlag("eof-reached") && Field(service, "_suppressedEpisodeEnd") != null,
                "Held successful seek did not suppress EOF.");
            QueueLegacyQuality();
            await CancelPlayAsync();
            await Until(() => Field(service, "_qualitySwitchActive") is false, "Uninvoked OSC selection remained busy.");
            await Task.Yield();
            Check(!seekToken.IsCancellationRequested && service.IsSwitchingContent && service.IsLoading &&
                Field(service, "_suppressedEpisodeEnd") != null && endedDuringSeek == 0,
                "Canceled OSC dispatch released the still-running seek.");
            wire.ReplanRelease.TrySetResult();
            await Until(() => (long)Field(service, "_playbackFileGeneration")! > beforeSeek && !service.IsLoading &&
                !service.IsSwitchingContent && Lead() == 0 && !mpv.GetPropertyFlag("eof-reached"), "Seek did not reload after OSC cancellation.");
            Check(endedDuringSeek == 0 && !service.IsPostRollActive && overlay.Visibility == Visibility.Collapsed,
                "The outgoing file presented an ended card over a successful seek.");
        }
        finally
        {
            service.ShowPlayingNextRequested -= ObserveSeekEnd;
            wire.ReplanRelease.TrySetResult();
            wire.ReplanRelease = null;
            wire.AcceptReplan = wire.ReplanEntered = false;
            seekPlan.SetValue(service, priorPlan);
        }
        wire.NextUpFailures = 1;
        wire.NextUpSeconds = 10;
        Call(service, "RefreshNextUpAfterReconnect");
        await Until(() => wire.NextUpFailures == 0 && Lead() == 10, "A transient reconnect error lost Next Up.");
        wire.LegacyNextUp = true;
        Call(service, "RefreshNextUpAfterReconnect");
        await Until(() => Lead() == 30, "An older server without the effective endpoint lost its default on reconnect.");
        wire.LegacyNextUp = false;
        wire.NextUpSeconds = 0;
        Call(service, "RefreshNextUpAfterReconnect");
        await Until(() => Lead() == 0, "The returning modern server did not restore At end.");
        Program.Log("PASS: reconnect retries a transient failure and respects the older server default.");
        if (service.IsPostRollActive) Call(service, "ReturnFromPostRollPreview");
        wire.NextUpReadRelease = new(TaskCreationOptions.RunContinuationsAsynchronously);
        wire.NextUpEnabled = false;
        Changed();
        await Until(() => Lead() == -1 && wire.NextUpReadEntered, "The active read did not hold the episode boundary.");
        mpv.SetProperty("loop-file", "no");
        mpv.Seek(29.8);
        await Until(() => Field(service, "_pendingEpisodeEnd") != null, "True EOF did not wait for the pending choice.");
        Check(overlay.Visibility == Visibility.Collapsed && Field(window, "_playingNextTimer") == null, "A pending read started a countdown.");
        service.SeekTo(5);
        mpv.Play();
        wire.NextUpReadRelease.TrySetResult();
        await Until(() => Lead() == -2 && mpv.Position < 15, "Seeking back did not retire the pending end.");
        Check(service.State != PlayerState.Idle && !service.IsPostRollActive, "A stale Off closed a resumed episode.");
        Program.Log("PASS: a successful seek back retires the held EOF before Off resolves.");

        service.Minimize();
        var beforeEnd = (long)Field(service, "_episodeSeek")!;
        wire.ReplanRelease = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var audio = service.SwitchAudioTrackAsync(1);
        await Until(() => wire.ReplanEntered, "Audio switch did not start before EOF.");
        mpv.Seek(29.8);
        await Until(() => mpv.IsPaused && mpv.GetPropertyFlag("eof-reached") && Field(service, "_suppressedEpisodeEnd") != null,
            "Audio switch did not hold the native EOF.");
        // Model the temporary subtitle drain taking ownership before the first
        // rejection, then releasing it before the next switch claims the file.
        var drain = Call(service, "BeginPlaybackBusy", false, null);
        wire.ReplanRelease.TrySetResult();
        await audio;
        Check(Call(service, "ReleasePlaybackBusy", drain, null, false) != null, "Drain lost its busy claim.");
        wire.ReplanEntered = false;
        wire.ReplanRelease = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var quality = service.SelectQualityAsync("720p");
        await Until(() => wire.ReplanEntered, "Successor quality switch did not start.");
        Check((long)Field(service, "_episodeSeek")! == beforeEnd, "EOF escaped the intervening busy claim.");
        wire.ReplanRelease.TrySetResult();
        await quality;
        wire.ReplanRelease = null;
        wire.ReplanEntered = false;
        await Until(() => service.State == PlayerState.Minimized && (long)Field(service, "_episodeSeek")! > beforeEnd,
            "Consecutive refused switches lost the compact Off completion.");

        var output = Field(service, "_nativeOutputOwner")!;
        var play = (long)Field(service, "_playRequestGeneration")!;
        await CancelPlayAsync();
        Check((long)Field(service, "_playRequestGeneration")! > play && ReferenceEquals(output, Field(service, "_nativeOutputOwner")) &&
            Field(output, "EpisodeEndConsumed") is true && mpv.IsPaused && wire.Starts == starts,
            "Canceled reservation did not leave the same file at EOF.");
        service.SeekTo(5);
        mpv.Play();
        await Until(() => mpv.Position < 15 && !mpv.IsPaused && !mpv.GetPropertyFlag("eof-reached") &&
            Field(output, "EpisodeEndConsumed") is false, "Replay did not rearm completion after leaving EOF.");
        beforeEnd = (long)Field(service, "_episodeSeek")!;
        mpv.Seek(29.8);
        await Until(() => mpv.IsPaused && mpv.GetPropertyFlag("eof-reached") && (long)Field(service, "_episodeSeek")! > beforeEnd,
            "Canceled replacement left completion disarmed on replay.");
        Check(service.State == PlayerState.Minimized && !service.IsPostRollActive, "Replay ignored compact Off.");

        service.SeekTo(5);
        mpv.Play();
        await Until(() => mpv.Position < 15 && !mpv.IsPaused && Field(output, "EpisodeEndConsumed") is false,
            "Could not rearm before plan invalidation.");
        beforeEnd = (long)Field(service, "_episodeSeek")!;
        var invalidationGate = (SemaphoreSlim)Field(Field(service, "_playbackManager")!, "_replanGuard")!;
        await invalidationGate.WaitAsync();
        Task invalidation;
        try
        {
            invalidation = (Task)Call(service, "HandlePlanInvalidationAsync", new PlaybackPlanInvalidation("obsolete", "fixture"))!;
            mpv.Seek(29.8);
            await Until(() => mpv.IsPaused && mpv.GetPropertyFlag("eof-reached") && Field(service, "_suppressedEpisodeEnd") != null,
                "No-op plan invalidation dropped native EOF.");
            Check(!invalidation.IsCompleted && (long)Field(service, "_episodeSeek")! == beforeEnd, "EOF escaped invalidation.");
        }
        finally { invalidationGate.Release(); }
        await invalidation;
        await Until(() => mpv.IsPaused && mpv.GetPropertyFlag("eof-reached") && (long)Field(service, "_episodeSeek")! > beforeEnd,
            "No-op invalidation did not restore the surviving EOF.");

        foreach (var switchVersion in new[] { false, true })
        {
            service.SeekTo(5);
            mpv.Play();
            await Until(() => mpv.Position < 15 && !mpv.IsPaused && Field(output, "EpisodeEndConsumed") is false,
                "Surviving file did not rearm for a switch during replay.");
            beforeEnd = (long)Field(service, "_episodeSeek")!;
            wire.ReplanRelease = new(TaskCreationOptions.RunContinuationsAsynchronously);
            audio = service.SwitchAudioTrackAsync(1);
            await Until(() => wire.ReplanEntered, "Replay audio switch did not start.");
            mpv.Seek(29.8);
            await Until(() => mpv.IsPaused && mpv.GetPropertyFlag("eof-reached") && Field(service, "_suppressedEpisodeEnd") != null,
                "Replay audio switch did not hold EOF.");
            Task? version = null;
            if (switchVersion)
            {
                wire.FailStart = true;
                wire.StartRelease = new(TaskCreationOptions.RunContinuationsAsynchronously);
                version = service.SwitchVersionAsync(new() { FileId = 43 });
                await Until(() => wire.Starts == starts + 1, "Successor version switch did not start.");
                ++starts; // Only this explicit, rejected replacement may issue a start.
            }
            wire.ReplanRelease.TrySetResult();
            await audio;
            wire.ReplanRelease = null;
            wire.ReplanEntered = false;
            if (version != null)
            {
                Check(Field(service, "_suppressedEpisodeEnd") != null && (long)Field(service, "_episodeSeek")! == beforeEnd,
                    "Audio rejection consumed EOF owned by the version switch.");
                wire.StartRelease!.TrySetResult();
                await version;
                wire.StartRelease = null;
                wire.FailStart = false;
            }
            await Until(() => (long)Field(service, "_episodeSeek")! > beforeEnd && Field(output, "EpisodeEndConsumed") is true,
                switchVersion ? "Version rejection lost inherited EOF." : "Audio rejection lost EOF after a canceled replacement.");
            Check(ReferenceEquals(output, Field(service, "_nativeOutputOwner")) && service.State == PlayerState.Minimized &&
                mpv.IsPaused && !service.IsPostRollActive && wire.Starts == starts, "Rejected replay switch ignored compact Off.");
        }

        service.SeekTo(5);
        mpv.Play();
        wire.NextUpEnabled = true;
        Changed();
        await Until(() => Lead() == 0 && mpv.Position < 15 && !mpv.IsPaused && Field(output, "EpisodeEndConsumed") is false,
            "Could not rearm At end before canceling a replacement.");
        var claim = Call(service, "BeginPlaybackBusy", false, null);
        mpv.Seek(29.8);
        await Until(() => mpv.IsPaused && mpv.GetPropertyFlag("eof-reached") && Field(service, "_suppressedEpisodeEnd") != null,
            "The file did not reach EOF under the temporary claim.");
        var presentations = 0;
        void CountEnded(bool ended) { if (ended) ++presentations; }
        service.ShowPlayingNextRequested += CountEnded;
        // Release and cancel on the same UI turn, before the queued card can commit.
        play = (long)Field(service, "_playRequestGeneration")!;
        Check(Call(service, "ReleasePlaybackBusy", claim, null, true) != null && Field(service, "_interruptedEpisodeEnd") != null &&
            !service.IsPostRollActive, "The ended card was not queued before cancellation.");
        await CancelPlayAsync();
        await Until(() => service.IsPostRollVideoEnded && overlay.Visibility == Visibility.Visible && Field(window, "_playingNextTimer") != null,
            "Canceled replacement discarded the queued ended card.");
        await Task.Yield();
        service.ShowPlayingNextRequested -= CountEnded;
        Check(presentations == 1 && (long)Field(service, "_playRequestGeneration")! > play &&
            ReferenceEquals(output, Field(service, "_nativeOutputOwner")) && wire.Starts == starts,
            "Canceled replacement did not present the surviving file's end exactly once.");
        wire.NextUpEnabled = false;
        Changed();
        await Until(() => Lead() == -2 && !service.IsPostRollActive && overlay.Visibility == Visibility.Collapsed,
            "Off did not dismiss the rebound card.");
        service.Expand();
        service.SeekTo(5);
        mpv.Play();
        await Until(() => mpv.Position < 15 && !mpv.IsPaused, "Could not resume after compact replay.");

        wire.NextUpReadEntered = false;
        wire.NextUpReadRelease = new(TaskCreationOptions.RunContinuationsAsynchronously);
        // Deliver the echo synchronously during the first invalidation. Reserving
        // outside registration used to let the outer call cancel the newer reader.
        void Echo()
        {
            service.StillWatchingChanged -= Echo;
            Changed();
        }
        service.StillWatchingChanged += Echo;
        Changed();
        await Until(() => Lead() == -1 && wire.NextUpReadEntered, "The second read did not hold.");
        mpv.Seek(29.8);
        await Until(() => Field(service, "_pendingEpisodeEnd") != null, "The second true EOF did not wait for Off.");
        Call(service, "RetireEpisodeEnd", true);
        Check(Field(service, "_pendingEpisodeEnd") == null, "A pending seek left EOF active.");
        Call(service, "RestoreRefusedEpisodeEnd");
        Check(Field(service, "_pendingEpisodeEnd") != null, "A refused seek lost the original EOF.");
        wire.NextUpReadRelease.TrySetResult();
        await Until(() => service.State == PlayerState.Idle, "Resolving Off at EOF did not close the player.");
        Check(wire.Starts == starts && Field(window, "_playingNextTimer") == null, "Off at EOF started another episode.");
        Program.Log("PASS: native EOF during a held refresh waits for Off and closes without a countdown or automatic start.");

        wire.NextUpReadRelease = null;
        await service.PlayAsync("episode-1", fromStart: true);
        await Until(() => service.State == PlayerState.Expanded && !service.IsLoading && Lead() == -2 &&
            (bool)Field(service, "_transportHasFirstOutput")!, "Expanded replay did not load with Next Up Off.");
        var closes = (long)Field(service, "_closeGeneration")!;
        var replayMpv = service.Mpv!;
        var exitCount = 0;
        var savesBeforeExit = wire.CompletedSubtitleSaves;
        var savesAtExit = 0;
        void CountExits() { ++exitCount; savesAtExit = wire.CompletedSubtitleSaves; }
        service.PlaybackEnded += CountExits;
        try
        {
            typeof(PlayerService).GetField("_activeTransportPlan", Flags)!.SetValue(service,
                PlaybackTransportPlanner.Plan("remux", "/video.y4m"));
            wire.ReplanEntered = false;
            wire.ReplanRelease = new(TaskCreationOptions.RunContinuationsAsynchronously);
            service.SeekTo(10);
            await Until(() => wire.ReplanEntered, "Expanded remux seek did not start.");
            replayMpv.SetProperty("loop-file", "no");
            replayMpv.Seek(29.8);
            await Until(() => replayMpv.GetPropertyFlag("eof-reached") && replayMpv.IsPaused &&
                Field(service, "_suppressedEpisodeEnd") != null, "Expanded remux seek did not hold EOF.");
            await VerifyDeferredSubtitleOffSaveAsync(cancelPlay: false);
            await Until(() => service.State == PlayerState.Idle, "Expanded Off did not close after the subtitle save.");
            Check(exitCount == 1 && savesAtExit == savesBeforeExit + 1 &&
                (long)Field(service, "_closeGeneration")! == closes + 1 && wire.Starts == starts + 1,
                "Expanded Off did not exit exactly once after the subtitle save.");
        }
        finally
        {
            service.PlaybackEnded -= CountExits;
            wire.ReplanRelease?.TrySetResult();
            wire.ReplanRelease = null;
        }

        foreach (var scenario in new[] { "seek", "quality", "canceled drain", "canceled during bitmap", "bitmap preempt",
            "OSC drain", "quality drain", "audio drain", "bitmap OSC audio", "second refusal", "reindexed refusal",
            "fast version refusal", "seek publication" })
        {
            await service.PlayAsync("episode-1", fromStart: true);
            await Until(() => service.State == PlayerState.Expanded && !service.IsLoading && Lead() == -2 &&
                Field(service, "_loadedMediaInitCts") == null && Field(service, "_transportHasFirstOutput") is true,
                "Could not start the deferred sidecar case.");
            starts = wire.Starts;
            using var text = new SubtitleSidecarOwnershipNativeFixture.HeldSubtitleServer(oversized: false);
            var manager = (PlaybackManager)Field(service, "_playbackManager")!;
            var session = manager.CurrentSession!;
            var track = new SiloPlayer.Core.Models.Playback.SubtitleTrackInfo
            {
                MediaFileId = session.MediaFileId, Index = 0, TrackId = "fixture-text", Source = "external",
                Codec = "srt", Language = "eng", Url = text.Origin + "/eng.srt"
            };
            if (scenario == "reindexed refusal")
            {
                track.Source = "downloaded";
                track.Id = 17;
                track.SyncKey = "stored-17";
            }
            lock (manager.SubtitleInventorySyncRoot) session.SubtitleUrls.Add(track);
            var save = new PreparationGate();
            var previousSaves = wire.CompletedSubtitleSaves;
            wire.ExpectedSubtitleIndex = SubtitleAutoSelect.PlaybackPreferenceIndex(track, session, manager.WatchDetail);
            wire.SubtitleSave = save;
            wire.ReplanEntered = false;
            wire.ReplanRelease = new(TaskCreationOptions.RunContinuationsAsynchronously);
            var repeatRefusal = scenario is "second refusal" or "reindexed refusal" or "fast version refusal";
            var switchDrain = repeatRefusal || scenario is "OSC drain" or "quality drain" or "audio drain";
            var bitmap = scenario is "canceled during bitmap" or "bitmap preempt" or "bitmap OSC audio";
            wire.HoldCanceledReplan = scenario == "canceled drain" || switchDrain;
            exitCount = savesAtExit = 0;
            service.PlaybackEnded += CountExits;
            using var stop = new CancellationTokenSource();
            try
            {
                Task? switching = null;
                if (scenario != "quality")
                {
                    typeof(PlayerService).GetField("_activeTransportPlan", Flags)!.SetValue(service,
                        PlaybackTransportPlanner.Plan("remux", "/video.y4m"));
                    if (scenario == "seek publication") await Task.Run(() => service.SeekTo(10));
                    else service.SeekTo(10);
                }
                else switching = service.SelectQualityAsync("720p");
                await Until(() => wire.ReplanEntered, "Sidecar case did not start its replan.");
                async Task DeferTextAsync()
                {
                    await service.SetSubtitleTrackAndPersistAsync(1, track.Language, track);
                    Check(!text.Entered.Task.IsCompleted && Field(service, "_pendingSubtitlePreferenceIndex") is 0,
                        "Busy replan did not defer the text choice.");
                }
                if (!bitmap) await DeferTextAsync();
                var player = service.Mpv!;
                player.SetProperty("loop-file", "no");
                player.Seek(29.8);
                await Until(() => player.GetPropertyFlag("eof-reached") && Field(service, "_suppressedEpisodeEnd") != null,
                    "Sidecar case did not hold native EOF.");
                if (scenario == "canceled drain")
                {
                    var seekToken = ((CancellationTokenSource)Field(service, "_seekRestartCts")!).Token;
                    switching = service.PlayAsync("episode-2", cancellationToken: stop.Token);
                    await Until(() => seekToken.IsCancellationRequested && Field(service, "_playDrainPending") is true,
                        "Replacement did not drain the deferred sidecar's seek.");
                    stop.Cancel();
                    await Until(() => !service.IsSwitchingContent, "Canceled play did not abandon the drain.");
                }
                else if (scenario == "seek publication")
                {
                    var decision = new PreparationGate();
                    wire.SeekDecision = decision;
                    wire.AcceptReplan = true;
                    wire.ReplanRelease.TrySetResult();
                    try
                    {
                        await decision.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
                        var seekToken = ((CancellationTokenSource)Field(service, "_seekRestartCts")!).Token;
                        switching = service.SwitchAudioTrackAsync(1);
                        Check(seekToken.IsCancellationRequested && !switching.IsCompleted, "Audio did not retire the decoded seek.");
                        await CancelPlayAsync();
                    }
                    finally
                    {
                        wire.AcceptReplan = false;
                        wire.SeekDecision = null;
                        decision.Release.TrySetResult();
                    }
                }
                else if (switchDrain)
                {
                    var seekToken = ((CancellationTokenSource)Field(service, "_seekRestartCts")!).Token;
                    if (scenario == "OSC drain") QueueLegacyQuality();
                    else switching = repeatRefusal || scenario == "audio drain" ? service.SwitchAudioTrackAsync(1) : service.SelectQualityAsync("720p");
                    await Until(() => seekToken.IsCancellationRequested, $"{scenario}: switch did not cancel the held seek.");
                    await CancelPlayAsync();
                }
                else if (bitmap)
                {
                    wire.ReplanEntered = false;
                    switching = SwitchBitmapSubtitleAsync(index: 1);
                    await Until(() => wire.ReplanEntered, "Bitmap did not take over the seek.");
                    await DeferTextAsync();
                    if (scenario == "bitmap OSC audio")
                    {
                        QueueLegacyQuality();
                        var revision = (long)Field(service, "_playbackBusyRevision")!;
                        var preempt = service.SwitchAudioTrackAsync(1);
                        Check(!preempt.IsCompleted && (long)Field(service, "_playbackBusyRevision")! > revision,
                            "Audio did not preempt the queued quality selection during bitmap drain.");
                        switching = Task.WhenAll(switching, preempt);
                    }
                    else if (scenario == "bitmap preempt")
                    {
                        var revision = (long)Field(service, "_playbackBusyRevision")!;
                        var preempt = (Task)Call(service, "SwitchQualityTierAsync", "720p", null, null)!;
                        Check(!preempt.IsCompleted && (long)Field(service, "_playbackBusyRevision")! > revision,
                            "Quality did not preempt the bitmap worker after text was deferred.");
                        switching = Task.WhenAll(switching, preempt);
                    }
                    await CancelPlayAsync();
                }
                wire.ReplanRelease.TrySetResult();
                await text.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
                await Task.Yield();
                if (scenario == "seek publication")
                    Check(ReferenceEquals(manager.CurrentSession, session), "The canceled seek published an unloaded inventory.");
                Check(!service.IsSwitchingContent && !service.IsLoading && Field(service, "_qualitySwitchActive") is false &&
                    service.State == PlayerState.Expanded && Field(service, "_closing") is false &&
                    !save.Entered.Task.IsCompleted, "Off closed the input before the deferred sidecar could execute.");
                if (scenario == "fast version refusal")
                {
                    // Deliver cancellation only once the version refusal has already
                    // checked the in-flight slot, independent of HTTP scheduling.
                    var read = typeof(PlayerService).GetField("_subtitleReadOperation", Flags)!;
                    var held = read.GetValue(service);
                    Check(held != null, "No rescued read to interrupt.");
                    read.SetValue(service, null);
                    wire.FailStart = true;
                    try
                    {
                        await service.SwitchVersionAsync(new() { FileId = 43 });
                        ++starts;
                        Check(wire.Starts == starts && !service.IsSwitchingContent && ReferenceEquals(session, manager.CurrentSession) &&
                            !save.Entered.Task.IsCompleted && exitCount == 0, "Version refusal did not leave the rescue in flight.");
                    }
                    finally
                    {
                        wire.FailStart = false;
                        read.SetValue(service, held);
                        Call(service, "CancelSubtitleSelectionRead");
                    }
                    await Until(() => text.EnglishRequests >= 2, "The surviving file did not retry the interrupted read.");
                    text.Release.TrySetResult();
                }
                else if (repeatRefusal)
                {
                    if (scenario == "reindexed refusal")
                    {
                        // Model a stored-list refresh retaining the same row and preference.
                        lock (Field(service, "_subtitleTrackStateLock")!)
                        lock (manager.SubtitleInventorySyncRoot)
                        {
                            track.Index = 1;
                            typeof(PlayerService).GetField("_activeSubtitleServerIndex", Flags)!.SetValue(service, track.Index);
                            typeof(PlayerService).GetField("_pendingSubtitlePreferenceIndex", Flags)!.SetValue(service, track.Index);
                            wire.ExpectedSubtitleIndex = SubtitleAutoSelect.PlaybackPreferenceIndex(track, session, manager.WatchDetail);
                        }
                    }
                    wire.ReplanEntered = wire.HoldCanceledReplan = false;
                    wire.ReplanRelease = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    var second = service.SelectQualityAsync("720p");
                    await Until(() => wire.ReplanEntered && service.IsSwitchingContent, "Second switch did not interrupt the read.");
                    text.Release.TrySetResult();
                    await switching!.WaitAsync(TimeSpan.FromSeconds(5));
                    Check(!save.Entered.Task.IsCompleted && exitCount == 0 && Field(service, "_pendingSubtitlePreferenceIndex") is int pending &&
                        pending == (scenario == "reindexed refusal" ? 1 : 0),
                        "The interrupted sidecar was saved, dropped or closed before the second refusal.");
                    switching = second;
                    wire.ReplanRelease.TrySetResult();
                }
                else text.Release.TrySetResult();
                try { await save.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5)); }
                catch (TimeoutException ex)
                {
                    throw new TimeoutException($"{scenario}: the deferred subtitle preference was not saved.", ex);
                }
                Check(player.GetPropertyDouble("sid") > 0 && Field(service, "_closing") is false,
                    "Off closed the input before the text preference was saved.");
                if (repeatRefusal)
                    Check(ReferenceEquals(Field(service, "_executedSubtitleTrack"), track) && service.ActiveSubtitleServerIndex == track.Index,
                        "The retry did not execute the retained subtitle choice.");
                save.Release.TrySetResult();
                if (switching != null)
                {
                    try { await switching; }
                    catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
                }
                await Until(() => service.State == PlayerState.Idle && wire.CompletedSubtitleSaves == previousSaves + 1 && wire.Starts == starts,
                    $"{scenario}: Off did not close after exactly one text preference write.");
                Check(exitCount == 1 && savesAtExit == previousSaves + 1, $"{scenario}: Off exited before saving the text choice.");
            }
            finally
            {
                service.PlaybackEnded -= CountExits;
                wire.HoldCanceledReplan = false;
                wire.ReplanRelease.TrySetResult();
                wire.ReplanRelease = null;
                save.Release.TrySetResult();
                wire.SubtitleSave = null;
                wire.ExpectedSubtitleIndex = -1;
            }
        }

        wire.NextUpEnabled = true;
        await service.PlayAsync("episode-1", fromStart: true);
        await Until(() => !service.IsLoading && Lead() == 0 && Field(service, "_transportHasFirstOutput") is true,
            "Manual navigation case did not start.");
        var osc = service.Mpv!;
        if (!ReferenceEquals(mpv, osc)) await LoadProductionOsc(osc);
        service.SetNextEpisodeHint(service.ContentId!, "episode-2", "Next", "Synthetic Show", null, null, seasonNumber: 1, episodeNumber: 2);
        starts = wire.Starts;
        await CancelPlayAsync();
        await WaitForOscOwner(service);
        osc.SendScriptMessage("completion-sample-pill");
        Check((await QueryOsc(osc)).GetProperty("sampled_pill").GetBoolean(), "Canceled play hid the enabled pill.");
        wire.NextUpEnabled = false;
        Changed();
        await Until(() => Lead() == -2, "Live Off did not resolve after cancellation.");
        osc.SendScriptMessage("completion-sample-pill");
        Check(!(await QueryOsc(osc)).GetProperty("sampled_pill").GetBoolean(), "Lua ignored Off after cancellation.");
        osc.SendScriptMessage("completion-manual-next");
        await Until(() => service.ContentId == "episode-2" && wire.Starts == starts + 1 && !service.IsLoading,
            "Manual Next Episode lost its surviving OSC owner.");
    }

    // The client disposes the response after decoding the decision, just before
    // returning it to the manager. Only the background seek uses this barrier.
    private sealed class HeldDecisionResponse(PreparationGate gate) : HttpResponseMessage(HttpStatusCode.OK)
    {
        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (disposing && gate.Entered.TrySetResult())
                Check(gate.Release.Task.Wait(TimeSpan.FromSeconds(10)), "Seek publication was not released.");
        }
    }

    private sealed class Wire(string origin) : HttpMessageHandler
    {
        internal readonly Dictionary<string, PreparationGate> HeldPreparations = [];
        internal bool HasSeries = true;
        internal bool Dates;
        internal bool LiveSettings, AutoSkipCredits, ShowMarkerSource;
        internal string IntroMode = "ask";
        internal int NextUpSeconds, CreditsWrites, LiveSettingsReads;
        internal bool NextUpFixture, NextUpEnabled, NextUpReadEntered, LegacyNextUp, NextUpUnavailable;
        internal int NextUpFailures;
        internal TaskCompletionSource? NextUpReadRelease, ReplanRelease, StartRelease;
        internal PreparationGate? SubtitleSave, SeekDecision;
        internal int ExpectedSubtitleIndex = -1;
        internal int CompletedSubtitleSaves;
        internal bool ReplanEntered, AcceptReplan, HoldCanceledReplan;
        internal int VideoSkipForward = 30, SubtitleOffsetMs;
        internal double PlaybackSpeed = 1;
        internal string BufferingMode = "always";
        internal int Stops, Starts, Advances;
        internal bool FailStart, FailAdvance, HoldAdvance, HasEpisodes, HasEpisodeRange;
        internal PreparationGate? Skip;
        private bool _alternateNext;
        internal bool HideImages=true, HoldStill;
        internal bool AutoPlayProfile=true;
        internal bool FailAutoPlayRead;
        internal bool? AutoPlayDeviceOverride;
        internal bool AutoPlay {get=>AutoPlayDeviceOverride ?? AutoPlayProfile;set{AutoPlayProfile=value;AutoPlayDeviceOverride=null;}}
        internal int AutoPlayProfileWrites, AutoPlayOverrideDeletes;
        internal int AutoPlayReadCancellations, AutoPlayReads, AutoPlayReadFailures;
        internal bool AutoPlayEndpointMissing, ThrowAutoPlayReads;
        internal TaskCompletionSource? AutoPlayReadEntered, AutoPlayReadRelease;
        internal byte[] StillPng=[];
        internal readonly TaskCompletionSource StillEntered=new(TaskCreationOptions.RunContinuationsAsynchronously),StillRelease=new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly List<string> WatchQueries=[];
        internal readonly TaskCompletionSource AdvanceEntered=new(TaskCreationOptions.RunContinuationsAsynchronously),AdvanceRelease=new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal List<double> Progress = [];
        // Finished-preview cases: a watch backdrop per content id, its response, and responses held open.
        internal readonly Dictionary<string,string> BackdropFor=[];
        internal readonly Dictionary<string,(HttpStatusCode Status,byte[] Body)> Backdrops=[];
        internal readonly Dictionary<string,TaskCompletionSource> HeldBackdrops=[];
        internal readonly System.Collections.Concurrent.ConcurrentDictionary<string,int> BackdropRequests=new();
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Check(request.RequestUri!.Host == "hud-completion.fixture.invalid", "Unexpected fixture origin.");
            var path = request.RequestUri.AbsolutePath;
            if(path.StartsWith("/backdrops/",StringComparison.Ordinal))
            {
                BackdropRequests.AddOrUpdate(path,1,(_,count)=>count+1);
                if(HeldBackdrops.TryGetValue(path,out var release)) await release.Task;
                return Backdrops.TryGetValue(path,out var backdrop)
                    ? new(backdrop.Status){Content=new ByteArrayContent(backdrop.Body)} : new(HttpStatusCode.NotFound);
            }
            if(path.EndsWith(".png"))
            {
                if(HoldStill) { StillEntered.TrySetResult(); await StillRelease.Task; }
                return new(HttpStatusCode.OK){Content=new ByteArrayContent(StillPng)};
            }
            if(path=="/api/v2/settings/contract/capabilities") return Json(new {api_version=1,manifest_revision=NextUpFixture ? (LegacyNextUp ? 32 : 33) : LiveSettings ? 24 : 17,supports_batched_effective=true,supports_idempotent_writes=LiveSettings || NextUpFixture});
            if (LiveSettings && path == "/api/v2/profiles")
                return Json(new { items = new[] { new { id = "fixture", auto_skip_credits = AutoSkipCredits } } });
            if (LiveSettings && path == "/api/v2/settings/values/playback.auto_skip_credits")
            {
                if (request.Method == HttpMethod.Delete) return new(HttpStatusCode.NoContent);
                using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
                AutoSkipCredits = body.RootElement.GetProperty("value").GetBoolean();
                Interlocked.Increment(ref CreditsWrites);
                return Json(new { key = "playback.auto_skip_credits", value = AutoSkipCredits });
            }
            if (LiveSettings && path is ("/api/v2/settings/values/playback.intro_skip_mode"
                or "/api/v2/settings/values/playback.next_up_prompt_seconds"
                or "/api/v2/settings/values/playback.show_marker_source"))
            {
                if (request.Method == HttpMethod.Delete) return new(HttpStatusCode.NoContent);
                using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
                var value = body.RootElement.GetProperty("value");
                var key = path.Split('/').Last();
                if (key == "playback.intro_skip_mode") IntroMode = value.GetString()!;
                else if (key == "playback.next_up_prompt_seconds") NextUpSeconds = value.GetInt32();
                else ShowMarkerSource = value.GetBoolean();
                return Json(new { key, value });
            }
            if(path=="/api/v2/settings/values/playback.auto_play_next")
            {
                if(request.Method==HttpMethod.Put)
                {
                    using var body=JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
                    AutoPlayProfile=body.RootElement.GetProperty("value").GetBoolean();
                    Interlocked.Increment(ref AutoPlayProfileWrites);
                    return Json(new {key="playback.auto_play_next",value=AutoPlayProfile});
                }
                if(request.Method==HttpMethod.Delete && request.RequestUri.Query.Contains("scope=profile_device",StringComparison.Ordinal))
                {
                    AutoPlayDeviceOverride=null;Interlocked.Increment(ref AutoPlayOverrideDeletes);
                    return new(HttpStatusCode.NoContent);
                }
            }
            if(path=="/api/v2/settings/values/effective")
            {
                if (NextUpFixture && request.RequestUri.Query.Contains("playback.next_up_prompt_seconds") &&
                    (LegacyNextUp || request.RequestUri.Query.Contains("playback.next_up_enabled")))
                {
                    if (NextUpReadRelease is { } wait)
                    {
                        NextUpReadEntered = true;
                        await wait.Task.WaitAsync(ct);
                    }
                    if (NextUpUnavailable) return new(HttpStatusCode.InternalServerError) { Content = new StringContent("{}") };
                    if (NextUpFailures > 0)
                    {
                        Interlocked.Decrement(ref NextUpFailures);
                        return new(HttpStatusCode.BadGateway) { Content = new StringContent("{}") };
                    }
                    if (LegacyNextUp) return new(HttpStatusCode.NotFound) { Content = new StringContent("{}") };
                    return Json(new { items = new object[] {
                        new { key = "playback.next_up_enabled", value = NextUpEnabled },
                        new { key = "playback.next_up_prompt_seconds", value = NextUpSeconds },
                        new { key = "playback.auto_play_next", value = true } } });
                }
                if(request.RequestUri.Query.Contains("playback.auto_play_next",StringComparison.Ordinal))
                {
                    Interlocked.Increment(ref AutoPlayReads);
                    if(AutoPlayEndpointMissing) return new(HttpStatusCode.NotFound){Content=new StringContent("{}")};
                    if(FailAutoPlayRead) return new(HttpStatusCode.ServiceUnavailable){Content=new StringContent("{}")};
                    if(ThrowAutoPlayReads || AutoPlayReadFailures>0)
                    {
                        if(AutoPlayReadFailures>0) Interlocked.Decrement(ref AutoPlayReadFailures);
                        throw new HttpRequestException("Synthetic autoplay read failure.");
                    }
                }
                var autoPlay=AutoPlay;
                var release=AutoPlayReadRelease;
                if(request.RequestUri.Query.Contains("playback.auto_play_next",StringComparison.Ordinal) && release is not null)
                {
                    AutoPlayReadEntered?.TrySetResult();
                    using var cancellation=ct.Register(()=>Interlocked.Increment(ref AutoPlayReadCancellations));
                    // Deliberately finish an old response even after cancellation;
                    // the product must also reject it by playback/read ownership.
                    await release.Task;
                }
                if (LiveSettings)
                {
                    if (request.RequestUri.Query.Contains("keys=playback.auto_skip_credits", StringComparison.Ordinal) &&
                        request.RequestUri.Query.Contains("keys=playback.auto_play_next", StringComparison.Ordinal))
                        Interlocked.Increment(ref LiveSettingsReads);
                    return Json(new { items = new[] {
                    new { key = "playback.auto_skip_credits", value = (object)AutoSkipCredits },
                    new { key = "playback.intro_skip_mode", value = (object)IntroMode },
                    new { key = "playback.auto_play_next", value = (object)autoPlay },
                    new { key = "playback.next_up_prompt_seconds", value = (object)NextUpSeconds },
                    new { key = "playback.show_marker_confidence", value = (object)false },
                    new { key = "playback.show_marker_source", value = (object)ShowMarkerSource },
                    new { key = "player.video_skip_forward_seconds", value = (object)VideoSkipForward },
                    new { key = "player.playback_speed", value = (object)PlaybackSpeed },
                    new { key = "player.subtitle_sync_ms", value = (object)SubtitleOffsetMs },
                    new { key = "playback.subtitle_appearance", value = (object)new { } },
                    new { key = "playback.buffering_quality_mode", value = (object)BufferingMode } }
                        .Where(item => request.RequestUri.Query.Contains("keys=" + item.key, StringComparison.Ordinal)) });
                }
                return Json(new {items=new[]{new {key="catalog.hide_unwatched_episode_images",value=HideImages},
                    new {key="playback.auto_play_next",value=autoPlay}}});
            }
            if (path.EndsWith("/capabilities") && path.Contains("/playback/")) return Json(new { allowed = true, state = "available", installation_id = "fixture-install", protocol_versions = new[] { 3 }, features = LiveSettings
                ? new[] { "fixed_media_file_v1", "buffering_quality_v1" } : new[] { "fixed_media_file_v1" } });
            if(path.Contains("/shuffles"))
            {
                if(request.Method==HttpMethod.Delete) return Json(new{});
                if (path.EndsWith("/skip"))
                {
                    if (Skip is { } skip)
                    {
                        skip.Entered.TrySetResult();
                        await skip.Release.Task.WaitAsync(ct);
                    }
                    _alternateNext = !_alternateNext;
                }
                if(path.EndsWith("/advance"))
                {
                    Advances++;
                    if(HoldAdvance) { AdvanceEntered.TrySetResult(); await AdvanceRelease.Task; }
                    if(FailAdvance) { Advances--; return new(HttpStatusCode.ServiceUnavailable){Content=new StringContent("{}")} ; }
                }
                return Json(new {id="fixture-shuffle",scope=new{kind="library",id="7",title="Synthetic library"},
                    current=new{content_id="shuffle-"+(Advances+1),type="episode",title="Shuffle episode"},
                    next=new{content_id="shuffle-"+(Advances+(_alternateNext ? 3 : 2)),type="episode",title="Next shuffle episode",
                        episode_labels=Dates ? "air_date" : null, air_date=Dates ? "2026-11-20" : null,
                        release_date=Dates ? "2026-11-21" : null}});
            }
            if ((HasEpisodes || HasEpisodeRange) && path.EndsWith("/series/series/seasons"))
                return Json(new { items = new[] { new { season_number = 1 } } });
            if (HasEpisodeRange && path.EndsWith("/series/series/seasons/1/episodes"))
                return Json(new { items = new object[]
                {
                    new { content_id = "previous-video", season_number = 1, episode_number = 1, title = "Previous video" },
                    new { content_id = "range-video", season_number = 1, episode_number = 2, title = "Range video", episode_number_end = 3,
                        spanned_episodes = new[] { new { content_id = "episode-1", episode_number = 3, title = "Finishing episode" } } },
                    new { content_id = "next-video", season_number = 1, episode_number = 4, title = "Next video" },
                } });
            if(HasEpisodes && path.EndsWith("/series/series/seasons/1/episodes")) return Json(new {items=new[]{
                new{content_id="episode-1",season_number=1,episode_number=1,title="Finishing episode"},
                new{content_id="episode-2",season_number=1,episode_number=2,title="Raw episode title"}}});
            if (Dates && path == "/api/v2/home/sections") return Json(new
            {
                sections = new[]
                {
                    new { section_type = "continue_watching", items = new[]
                    {
                        new {content_id="deck-dated", type="episode", series_title="League", title="Dated deck",
                            season_number=2026, episode_number=296, episode_labels=(string?)"air_date", air_date="2026-11-20"},
                        new {content_id="deck-numbered", type="episode", series_title="Numbered", title="Numbered deck",
                            season_number=1, episode_number=5, episode_labels=(string?)null, air_date="2026-11-20"},
                    }}
                }
            });
            if (path.Contains("/watch/"))
            {
                WatchQueries.Add(request.RequestUri.Query);
                var id=path.Split('/').Last();
                if (HeldPreparations.TryGetValue(id, out var preparation))
                {
                    preparation.Entered.TrySetResult();
                    await preparation.Release.Task;
                }
                return Json(new { content_id=id,type=HasSeries ? "episode" : "movie",title="Finishing episode",series_id=HasSeries ? "series" : null,series_title="Synthetic Show",season_number=1,episode_number=HasEpisodeRange ? 3 : 1,
                    backdrop_url=BackdropFor.GetValueOrDefault(id), episode_labels=Dates ? "air_date" : null, air_date=Dates ? "2026-11-20" : null,
                    versions=new[] {new {file_id=42,duration=30,container="y4m",codec_video="rawvideo",
                        credits=LiveSettings ? new { start_seconds=20, end_seconds=28, source="manual" } : null}} });
            }
            if (path == "/api/v2/subtitle-prefs/series" && request.Method == HttpMethod.Put && SubtitleSave is { } save)
            {
                using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
                Check(body.RootElement.GetProperty("subtitle_track_index").GetInt32() == ExpectedSubtitleIndex,
                    $"Expected subtitle preference index {ExpectedSubtitleIndex}.");
                save.Entered.TrySetResult();
                await save.Release.Task.WaitAsync(ct);
                ct.ThrowIfCancellationRequested();
                Interlocked.Increment(ref CompletedSubtitleSaves);
                return Json(body.RootElement);
            }
            if (path.EndsWith("/replan") && ReplanRelease is { } replan)
            {
                ReplanEntered = true;
                if (HoldCanceledReplan) { await replan.Task; ct.ThrowIfCancellationRequested(); }
                else await replan.Task.WaitAsync(ct);
                if (!AcceptReplan) return new(HttpStatusCode.UnprocessableEntity) { Content = new StringContent("{}") };
            }
            if (path.EndsWith("/progress"))
            {
                using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
                Progress.Add(json.RootElement.GetProperty("position").GetDouble()); return Json(new { outcome = "applied" });
            }
            if (request.Method == HttpMethod.Delete) { Interlocked.Increment(ref Stops); return Json(new { outcome = "stopped" }); }
            if (path.EndsWith("/start") || (AcceptReplan && path.EndsWith("/replan")))
            {
                var start = path.EndsWith("/start");
                if (start) ++Starts;
                if (start && StartRelease is { } releaseStart) await releaseStart.Task.WaitAsync(ct);
                if (start && FailStart) return new(HttpStatusCode.Forbidden){Content=new StringContent("{\"code\":\"denied\"}")};
                return Json(new { protocol_version = 3, outcome = "playable", session_id = "fixture-session", playback_plan = new { plan_id = start ? "fixture-plan" : "reload-plan", plan_attempt_key = start ? "fixture-key" : "reload-key", session_id = "fixture-session", effective_media_file_id = 42, delivery = "original_http", active_quality = "original", stream = new { url = origin + "/video.y4m", protocol = "http_progressive" }, timeline = new { can_seek_anywhere = true }, source = new { bitrate_kbps = 1536, duration_seconds = 30 }, selected_tracks = new { audio = new { id = "file:42:audio:0", index = 0 } }, subtitle = new { mode = "off", inventory = Array.Empty<object>() } } }, start ? null : SeekDecision);
            }
            return Json(new { items = Array.Empty<object>(), settings = Array.Empty<object>(), profiles = Array.Empty<object>(), sections = Array.Empty<object>() });
        }
        private static HttpResponseMessage Json(object value, PreparationGate? decision = null)
        {
            HttpResponseMessage response = decision == null ? new HttpResponseMessage(HttpStatusCode.OK) : new HeldDecisionResponse(decision);
            response.Content = new StringContent(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json");
            return response;
        }
    }
}
