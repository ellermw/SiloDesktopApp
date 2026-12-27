using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Text.Json;
using CommunityToolkit.Mvvm.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using SiloPlayer;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Playback;
using SiloPlayer.Core.Services;
using SiloPlayer.Helpers;
using SiloPlayer.Messaging;
using SiloPlayer.Player;
using SiloPlayer.Services;
using SiloPlayer.ViewModels;
using SiloPlayer.Views;

/// <summary>
/// Official silo-server #5512 (60ee51229) on the real shell, PlayerService and libmpv: a playback session that expired on
/// the server while the app still plays answers its session requests 404, and the player starts exactly one replacement
/// at its position with the same file, audio track and pause intent, instead of reopening the dead URL or ending in an
/// error. Media failures are real: the native direct reader loses its stream mid-play and the server refuses the
/// reconnect (an origin's 404, a proxy node's generic 410, or 503). A typed final 410 still leaves with its notice and no
/// new start; a 503 keeps the same attempt; a late answer for an attempt already replaced decides nothing. The "HLS"
/// cases give the expired attempt an HLS plan (so recovery goes through the recovery replan) while its bytes are a
/// progressive WAV: this fixture has no real HLS segmenter. Synthetic server only, no real proxy node.
/// Dispatch SILO_NATIVE_TEST_ONLY=expired-session-resume.
/// </summary>
internal static class ExpiredSessionResumeNativeFixture
{
    private const BindingFlags Flags = BindingFlags.Instance | BindingFlags.NonPublic;
    private const string Host = "expired-session.fixture.invalid";
    private const string Direct = "original_http";
    private const string Hls = "server_transcode_hls";
    private const double CutSeconds = 6;

    internal static async Task RunAsync()
    {
        using var origin = new MediaServer();
        using var proxy = new MediaServer();
        using var wire = new Wire(origin, proxy);
        using var http = new HttpClient(wire);
        var api = new SiloApiClient(http); api.SetBaseUrl("https://" + Host);
        using var auth = new AuthService(api, new AuthApi(api));
        auth.SetTokens("fixture-access", "fixture-refresh", 86400);
        auth.SetCurrentUser(new() { Id = "fixture", Username = "Fixture", Role = "user" });
        auth.SelectProfile("fixture", profile: new() { Id = "fixture", Name = "Fixture", IsPrimary = true });
        var settings = new SettingsService(Path.Combine(Program.ResultDirectory, "local"));
        var local = settings.Load(); local.SiloCastEnabled = false;
        local.TasteSeedDismissedProfileIds.AddRange(["fixture", "second"]); settings.Save(local);
        var slot = typeof(App).GetField("_services", BindingFlags.Static | BindingFlags.NonPublic)!;
        var main = typeof(App).GetProperty(nameof(App.MainWindowInstance))!;
        var original = slot.GetValue(null); var originalMain = main.GetValue(null);
        await using var provider = new ServiceCollection().AddSingleton(api).AddSingleton(auth).AddSingleton(settings).AddSingleton(http)
            .AddSingleton<CredentialStore>().AddSingleton<AuthApi>().AddSingleton<SettingsApi>().AddSingleton<CatalogApi>()
            .AddSingleton<RequestsApi>().AddSingleton<NotificationsApi>().AddSingleton<PlaybackApi>().AddSingleton<HistoryImportApi>()
            .AddSingleton<WatchProvidersApi>().AddSingleton<RecommendationsApi>().AddSingleton<CollectionsApi>()
            .AddSingleton<EventChannelClient>().AddSingleton<ThemeService>().AddSingleton<AccessibilityService>()
            .AddSingleton<NavigationService>().AddSingleton<MainViewModel>().AddSingleton<SettingsViewModel>()
            .AddSingleton<CardOverlayService>().AddSingleton<UICustomizationService>().AddSingleton<ToastService>()
            .AddSingleton<EpisodeSpoilerPreferences>().AddSingleton<PlayerService>()
            .AddSingleton<SiloPlayer.Services.SiloCast.SiloCastReceiverService>()
            .AddSingleton(new ImageService(Path.Combine(Program.ResultDirectory, "images")))
            .AddSingleton<ItemDetailPrefetchCache>()
            .AddTransient<ProfileSelectViewModel>().AddTransient<ServerSelectViewModel>().AddSingleton<HomeApi>().AddSingleton<HomeViewModel>().AddSingleton<AdminMonitorAuthority>()
            .AddSingleton(_ => new IssuesApi(api)).AddSingleton(sp => new IssueStatusStore(sp.GetRequiredService<IssuesApi>(), api, auth))
            .BuildServiceProvider();
        slot.SetValue(null, provider);
        var service = provider.GetRequiredService<PlayerService>();
        MainWindow? window = null;
        try
        {
            window = new MainWindow(); main.SetValue(null, window);
            var root = (FrameworkElement)window.Content;
            var nav = (NavigationView)root.FindName("NavView");
            nav.Loaded -= (RoutedEventHandler)typeof(MainWindow).GetMethod("NavView_Loaded", Flags)!.CreateDelegate(typeof(RoutedEventHandler), window);
            window.AppWindow.Move(new(-20000, -20000)); window.AppWindow.ResizeClient(new(1280, 720)); window.AppWindow.Show(false);
            await Task.Delay(120);
            var fixture = new Fixture(service, provider, auth, api, wire, origin, proxy, root);
            if (Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_ONLY") == "profile-switch-playback")
            {
                await fixture.ProfileSwitchAsync(window);
                return;
            }

            // A stale load must not steal the viewer's pause from the next
            // switch. A terminal failure must still receive it after release.
            Call(service, "BeginPlaybackBusy", true, null);
            var oldRevision = (long)Field(service, "_playbackBusyRevision")!;
            var current = Call(service, "BeginPlaybackBusy", true, null);
            Call(service, "RecordTransportPauseIntent", true);
            Check(Call(service, "TakeTransportPauseIntent", oldRevision) == null,
                "A superseded load consumed its successor's pause.");
            var receipt = Call(service, "ReleasePlaybackBusy", current, null, false)!;
            Check(receipt.GetType().GetProperty("PauseIntent")!.GetValue(receipt) is true && !service.IsLoading,
                "The failed switch lost the viewer's pause before Retry.");
            Program.Log("PASS: a failed switch preserves Retry pause across a stale load callback.");

            await fixture.InteractiveEndAsync();
            await fixture.ProgressFirstWhilePausedAsync();
            await fixture.MediaFailureWhilePausedAsync();
            await fixture.ResumeDuringRejectedReplanAsync();
            await fixture.CompletedAudiobookKeepaliveAsync(20);
            await fixture.CompletedAudiobookKeepaliveAsync(24, rejectSeek: true); // Catalog runs four seconds past the WAV.
            await fixture.CompletedAudiobookKeepaliveAsync(24, partOffset: 300);
            await fixture.CanceledPlayDuringRecoveryAsync();
            await fixture.CanceledPlayDuringRecoveryAsync(pauseDuringStart: true);
            await fixture.CanceledPlayDuringNativeLoadAsync();
            await fixture.CanceledPlayDuringSeekAsync();
            await fixture.CancelDuringInitialSubmissionAsync();
            await fixture.CanceledPlayDuringSubtitleAsync("audio");
            await fixture.CanceledPlayDuringSubtitleAsync("quality");
            await fixture.CanceledPlayDuringSubtitleAsync("legacy-quality");
            await fixture.CanceledPlayDuringSubtitleAsync("legacy-version");
            await fixture.CanceledPlayDuringSubtitleAsync("adopted");
            await fixture.CanceledPlayDuringSubtitleAsync("adopted-quality");
            await fixture.CanceledPlayDuringSubtitleAsync("adopted-quality-late-play");
            await fixture.CanceledPlayDuringSubtitleAsync("ended");
            await fixture.CanceledPlayDuringSubtitleAsync("adopted", replace: true);
            await fixture.CanceledPlayDuringSubtitleAsync("ended", replace: true);
            await fixture.CanceledPlayDuringSubtitleAsync("command-first", replace: true);
            await fixture.MediaFirstAsync("direct-origin-404", hls: false, proxyNode: false, MediaServer.Refusal.NotFound);
            await fixture.MediaFirstAsync("direct-proxy-410-then-control-404", hls: false, proxyNode: true, MediaServer.Refusal.Gone);
            await fixture.MediaFirstAsync("hls-origin-404", hls: true, proxyNode: false, MediaServer.Refusal.NotFound);
            await fixture.MediaFirstAsync("hls-503-then-404", hls: true, proxyNode: false, MediaServer.Refusal.NotFound, replanAnswers: ["unavailable", "missing"]);
            await fixture.DirectUnavailableThenMissingAsync();
            await fixture.FinalEndAsync("direct-proxy-410-unspecified", hls: false, "playback_session_ended", "Playback ended");
            await fixture.FinalEndAsync("hls-no-progress", hls: true, "playback_session_ended",
                "Playback stopped because it stalled for too long.", "no_progress");
            await fixture.FinalEndAsync("direct-admin", hls: false, "playback_session_ended",
                "An administrator ended this playback session.", "admin");
            await fixture.FinalEndAsync("hls-paused-timeout", hls: true, "playback_session_paused_timeout", "Playback stopped because it was paused for too long.");
            await fixture.AdminStopRaceAsync(progressFirst: false);
            await fixture.AdminStopRaceAsync(progressFirst: true);
            await fixture.AdminStopRaceAsync(progressFirst: true, holdAck: true);
            await fixture.AdminStopRaceAsync(progressFirst: true, delayedFrame: true);
            await fixture.ConcurrentAndLateKeepaliveAsync();
            await fixture.StaleReplanAnswerAsync();
            await fixture.ReplacementRefinementEndAsync(closeFirst: false);
            await fixture.PreparationEndAsync(progress: true);
            await fixture.PreparationEndAsync(progress: false);
            await fixture.PreparationEndAsync(progress: false, room: true);
            await fixture.ReplacementRefinementEndAsync(closeFirst: true);
            await fixture.AudiobookPreparationEndAsync();
            await fixture.AudiobookRecoveryEndAsync();
            await fixture.StoppedAudiobookAsync();
            await fixture.DelayedAudiobookContinuationAsync();
            await fixture.DelayedAudiobookContinuationAsync(viewerFirst: true);
            await fixture.DelayedAudiobookContinuationAsync(viewerFirst: true, decline: true);
            await fixture.DelayedAudiobookContinuationAsync(viewerFirst: true, decline: true, overlap: true);
            await fixture.DelayedAudiobookContinuationAsync(viewerFirst: true, decline: true, overlap: true, acceptedBetween: true);
            await fixture.DelayedAudiobookContinuationAsync(viewerFirst: true, decline: true, sleep: true);
            await fixture.DelayedAudiobookContinuationAsync(viewerFirst: true, decline: true, sleepDuring: "start");
            await fixture.DelayedAudiobookContinuationAsync(viewerFirst: true, decline: true, sleepDuring: "native");
            await fixture.DelayedAudiobookContinuationAsync(viewerFirst: true, decline: true, sleepDuring: "native", resumeThenPause: true);
            await fixture.PreparedRetirementAsync();
            await fixture.SoloAdmissionAsync();
            await fixture.PreparationEndAsync(progress: false, attach: true);
            Program.Log("PASS: an expired session (404) is replaced once at the current position with the same file, audio and pause intent, " +
                "from progress first, from direct and HLS media first, after a proxy's generic 410 and after a 503; a typed final 410 leaves " +
                "without a new start; concurrent and late answers start nothing more; the old URL is never reopened after a confirmed expiry.");
        }
        finally
        {
            if (service.State != PlayerState.Idle) await service.CloseAsync();
            Call(service, "ResetFailedMpvInitialization");
            window?.Close(); await Task.Delay(100); main.SetValue(null, originalMain); slot.SetValue(null, original);
        }
    }

    private sealed record Case(string Name, PlaybackManager Manager, string SessionId, MediaServer Media, MpvPlayer Mpv, int Starts);

    private sealed class Fixture(PlayerService service, IServiceProvider provider, AuthService auth, SiloApiClient api, Wire wire,
        MediaServer origin, MediaServer proxy, FrameworkElement root)
    {
        /// <summary>Progress first, unchanged: three failed reports while paused, one replacement that stays paused.</summary>
        internal async Task ProgressFirstWhilePausedAsync()
        {
            const string name = "progress-first-paused";
            var run = await BeginAsync(name, hls: false, proxyNode: false, cut: false);
            await Until(() => run.Mpv.Position >= 3, 10, name + ": the media did not play.");
            run.Mpv.Pause();
            await Until(() => service.IsPaused && run.Mpv.IsPaused, 3, name + ": the player did not pause.");
            await Task.Delay(300);
            var pausedAt = run.Mpv.Position;
            var clock = Stopwatch.StartNew();
            wire.Expire(run.SessionId);
            run.Media.Refuse(run.SessionId, MediaServer.Refusal.NotFound);

            await Until(() => wire.Starts > run.Starts, 40, name + ": three failed reports did not start a replacement.");
            var startedAfter = clock.Elapsed.TotalSeconds;
            Check(startedAfter >= 13, $"{name}: the replacement started {startedAfter:F1}s after the expiry, before three keepalive reports could fail.");
            await Until(() => Replaced(run), 20, name + ": the replacement did not load.");
            await Until(() => run.Mpv.Duration > 0, 10, name + ": the replacement did not load.");
            await Task.Delay(1000);
            AssertOneReplacement(run, expected: Math.Max(0, pausedAt - 2), tolerance: 0.6);
            Check(run.Mpv.IsPaused && service.IsPaused, name + ": the replacement did not keep the viewer's pause.");
            Check(wire.ProgressStatuses(run.SessionId).Count(status => status == 404) >= 3, name + ": the replacement did not come from three failed reports.");
            Check(wire.ReplanStatuses(run.SessionId).Length == 0, name + ": the expired session was replanned.");
            Program.Log($"PASS: {name}: paused at {pausedAt:F1}s, one replacement at {StartPosition():F1}s {startedAfter:F1}s after the expiry, still paused.");
            await EndAsync(run);
        }

        internal async Task MediaFailureWhilePausedAsync()
        {
            const string name = "direct-proxy-410-paused";
            var run = await BeginAsync(name, hls: false, proxyNode: true, cut: true);
            run.Mpv.Pause();
            await Until(() => service.IsPaused && run.Mpv.IsPaused, 3, name + ": the viewer pause did not settle.");
            var pausedAt = run.Mpv.Position;
            wire.Expire(run.SessionId);
            run.Media.Refuse(run.SessionId, MediaServer.Refusal.Gone);
            // Paused output cannot drain the six buffered seconds to EOF. Deliver
            // the same failure notification once the native reader has failed.
            await Until(() => run.Mpv.ReadMediaNetworkObservation().TransportFailing || wire.Starts > run.Starts,
                10, name + ": the native reader did not encounter the refusal.");
            if (wire.Starts == run.Starts) Call(run.Mpv, "ReportDirectStreamFailure", (object?)null);
            await Until(() => Replaced(run) && (bool)Field(service, "_transportHasFirstOutput")!,
                20, name + ": the replacement did not load.");
            AssertOneReplacement(run, expected: Math.Max(0, pausedAt - 2), tolerance: 0.6);
            Check(run.Mpv.GetPropertyFlag("pause") && service.IsPaused, name + ": media recovery lost the viewer pause.");
            await EndAsync(run);
        }

        internal async Task ResumeDuringRejectedReplanAsync()
        {
            const string name = "resume-during-rejected-replan";
            var run = await BeginAsync(name, hls: false, proxyNode: false, cut: false);
            service.SetPaused(true);
            await Until(() => service.IsPaused && run.Mpv.IsPaused, 3, name + ": pause did not settle.");
            var file = Field(service, "_playbackFileGeneration");
            wire.QueueReplan(run.SessionId, "unavailable");
            var hold = wire.HoldReplan(run.SessionId);
            var switching = service.SwitchAudioTrackAsync(0);
            try
            {
                if (await Task.WhenAny(wire.ReplanHeld.Task, switching).WaitAsync(TimeSpan.FromSeconds(5)) == switching)
                {
                    await switching;
                    throw new InvalidOperationException(name + ": audio switch finished before reaching the held replan.");
                }
                service.SetPaused(false);
                await Until(() => !service.IsPaused && !run.Mpv.IsPaused, 3, name + ": resume did not settle during the replan.");
            }
            finally { hold.TrySetResult(); }
            await switching;
            Check(wire.ReplanStatuses(run.SessionId).Contains(503) && !service.IsLoading &&
                Equals(file, Field(service, "_playbackFileGeneration")), name + ": rejected replan did not retain the input.");

            // The 20-second WAV ends early against the 1200-second plan.
            wire.Expire(run.SessionId);
            run.Mpv.Seek(18);
            await Until(() => Replaced(run), 10, name + ": premature EOF did not trigger recovery.");
            await PlayingAsync(run);
            await EndAsync(run);
        }

        internal async Task CompletedAudiobookKeepaliveAsync(int partDuration, int partOffset = 0, bool rejectSeek = false)
        {
            var duration = partOffset + partDuration;
            var name = $"completed-audiobook-keepalive-{duration}";
            var run = await BeginAsync(name, hls: false, proxyNode: false, cut: false, audiobookDuration: partDuration, partOffset: partOffset);
            // The native pause can arrive before the service accepts completion.
            var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void OnEof() => ended.TrySetResult();
            run.Mpv.EofReached += OnEof;
            try
            {
                run.Mpv.Seek(18);
                await ended.Task.WaitAsync(TimeSpan.FromSeconds(10));
            }
            finally { run.Mpv.EofReached -= OnEof; }
            await Until(() => run.Mpv.GetPropertyFlag("eof-reached") && run.Mpv.IsPaused && service.IsPaused &&
                service.Position == duration && wire.BookPositions.LastOrDefault() == duration * 1000,
                10, name + ": audiobook did not finish paused.");
            var completedWrites = wire.BookPositions.Count;
            var recoveryGate = (SemaphoreSlim)Field(service, "_streamRecoveryGate")!;
            for (var attempt = 0; attempt < 2; attempt++)
            {
                var previous = run with { SessionId = run.Manager.SessionId!, Starts = wire.Starts };
                Call(service, "OnProgressReportingFailed", "Fixture keepalive failure");
                await Until(() => Replaced(previous) && (bool)Field(service, "_transportHasFirstOutput")! && recoveryGate.CurrentCount == 1,
                    15, name + ": replacement did not load.");
                Check(service.IsPaused && run.Mpv.GetPropertyFlag("pause") && !run.Mpv.GetPropertyFlag("eof-reached"),
                    name + ": recovery replayed the end of the book.");
                Check(service.Position == duration, name + ": recovery moved the completed position.");
                Check(Math.Abs(StartPosition() - 18) < 0.6, name + ": replacement did not request the final two seconds of the WAV.");
                await Until(() => Math.Abs(run.Mpv.Position - 18) < 0.6, 3, name + ": decoder did not reload near the end of the final part.");
                using var start = JsonDocument.Parse(wire.StartBodies.Last());
                Check(start.RootElement.GetProperty("progress_persistence").GetString() == "client",
                    name + ": replacement enabled server-side file progress.");
            }
            if (partOffset > 0)
            {
                service.SetPaused(false);
                await Until(() => !run.Mpv.IsPaused && service.Position > partOffset + 17 && service.Position < partOffset + 20,
                    3, name + ": Play did not resume in the final seconds of the book.");
                await EndAsync(run);
                return;
            }
            if (rejectSeek)
            {
                // Keep the recovered WAV as the input but require a sequential remux replan for the seek.
                var session = run.Manager.SessionId!;
                var file = Field(service, "_playbackFileGeneration");
                Set(service, "_activeTransportPlan", PlaybackTransportPlanner.Plan("remux", run.Manager.StreamUrl));
                Set(service, "_canSeekAnywhere", false);
                wire.QueueReplan(session, "unavailable");
                service.SeekTo(5);
                await Until(() => wire.ReplanStatuses(session).Contains(503) && !service.IsLoading && Field(service, "_seekRestartCts") == null,
                    5, name + ": seek was not refused.");
                Check(Equals(file, Field(service, "_playbackFileGeneration")) && service.Position == duration && service.IsPaused,
                    name + ": refused seek did not retain the completed input.");
            }
            var beforeClose = wire.BookPositions.Count;
            await EndAsync(run);
            Check(wire.BookPositions.Count > beforeClose && wire.BookPositions.Skip(completedWrites).All(ms => ms == duration * 1000),
                name + ": recovery or close failed to save the completed position.");
        }

        private async Task CancelPlayAsync(Case run)
        {
            var gate = (SemaphoreSlim)Field(service, "_playRequestGate")!;
            using var stop = new CancellationTokenSource();
            await gate.WaitAsync();
            try
            {
                var generation = Field(service, "_playRequestGeneration");
                var pending = service.PlayAsync("another-episode", cancellationToken: stop.Token);
                await Until(() => !Equals(generation, Field(service, "_playRequestGeneration")), 5, "Play did not reserve its turn.");
                stop.Cancel();
                try { await pending; } catch (OperationCanceledException) { }
            }
            finally { gate.Release(); }
            Check(ReferenceEquals(service.Manager, run.Manager), "The canceled play replaced the active manager.");
        }

        private async Task CancelPlayInDrainAsync(Case run)
        {
            var gate = (SemaphoreSlim)Field(service, "_transportRestartGate")!;
            var revision = Field(service, "_playbackBusyRevision");
            using var request = new CancellationTokenSource();
            // Queue ahead of the play so we take the gate as soon as its drain cancels a held seek.
            var holdGate = gate.WaitAsync(TimeSpan.FromSeconds(5));
            var generation = Field(service, "_seekRestartGeneration");
            var play = service.PlayAsync("another-episode", cancellationToken: request.Token);
            Check(await holdGate, "Could not hold the transport gate.");
            try
            {
                await Until(() => !Equals(generation, Field(service, "_seekRestartGeneration")), 3, "The live play did not enter the drain.");
                Check(!play.IsCompleted, "The play did not wait for the held transport gate.");
                request.Cancel();
                await play.WaitAsync(TimeSpan.FromSeconds(5));
                Check(ReferenceEquals(service.Manager, run.Manager) && Equals(revision, Field(service, "_playbackBusyRevision")),
                    "The canceled drain replaced the manager or changed the busy revision.");
            }
            finally { gate.Release(); }
        }

        internal async Task CanceledPlayDuringSubtitleAsync(string scenario, bool replace = false)
        {
            var freshness = (WatchDetailFreshness<WatchDetailResponse>)Field(service, "_watchDetailFreshness")!;
            var detail = await freshness.ReadAsync("fixture-episode", _ => Task.FromResult(WatchDetail()), CancellationToken.None);
            detail.Versions[0].SubtitleTracks = [new() { Index = 2, Codec = "dvd_subtitle" }];
            wire.NextPlan = new(Direct, origin, BurnIn: true);
            await service.PlayAsync(detail.ContentId, fromStart: true, subtitleSelection: 0, prefetchedWatchDetail: detail);
            var manager = service.Manager!;
            var session = manager.CurrentSession!;
            var mpv = (MpvPlayer)Field(service, "_mpv")!;
            await Until(() => !service.IsLoading && !mpv.IsPaused && !service.IsPaused && service.ActiveSubtitleServerIndex == 0 &&
                Field(service, "_loadedMediaInitCts") == null, 10, "The playing burn-in did not settle.");
            var starts = wire.Starts;
            var load = Field(service, "_mpvLoadBusyRevision");
            var hold = wire.HoldReplan(session.SessionId);
            var notices = new ConcurrentQueue<string>();
            var notice = typeof(PlayerService).GetEvent("PlaybackNoticeShown", Flags)!;
            Action<string> record = notices.Enqueue;
            notice.GetAddMethod(true)!.Invoke(service, [record]);
            // The adoption barrier below holds the UI thread, so the HTTP response
            // must be able to publish without posting back to its dispatcher.
            var off = Task.Run(() => service.SetSubtitleTrackAndPersistAsync(0, null, null));
            try
            {
                await wire.ReplanHeld.Task.WaitAsync(TimeSpan.FromSeconds(5));
                await Until(() => mpv.IsPaused && service.IsLoading, 3, "Subtitle Off did not freeze the file.");
                var revision = Field(service, "_playbackBusyRevision");
                var queued = scenario switch
                {
                    "audio" => service.SwitchAudioTrackAsync(0),
                    "quality" => service.SelectQualityAsync("720p"),
                    _ => Task.CompletedTask,
                };
                if (scenario is "audio" or "quality")
                    Check(!queued.IsCompleted && !Equals(revision, Field(service, "_playbackBusyRevision")),
                        "The switch did not preempt Off before waiting for the gate.");
                if (scenario is "legacy-quality" or "legacy-version")
                {
                    var drain = Field(service, "_seekRestartGeneration");
                    var message = scenario == "legacy-quality" ? new[] { "silo-quality-select", "720p" }
                        : new[] { "silo-version-select", session.MediaFileId.ToString() };
                    Call(service, "OnScriptMessage", (object)message);
                    await Until(() => !Equals(drain, Field(service, "_seekRestartGeneration")) &&
                        !Equals(revision, Field(service, "_playbackBusyRevision")), 3, "The legacy switch did not enter its drain.");
                }
                if (scenario == "ended") wire.QueueReplan(session.SessionId, "playback_session_ended");
                using var stop = new CancellationTokenSource();
                var file = (long)Field(service, "_playbackFileGeneration")!;
                var gate = (SemaphoreSlim)Field(service, "_transportRestartGate")!;
                // Queue ahead of the replacement so its commit cannot hide an
                // outgoing recovery or outrun the queued session-end handler.
                var latePlay = scenario == "adopted-quality-late-play";
                var barrier = replace || latePlay ? gate.WaitAsync(TimeSpan.FromSeconds(8)) : null;
                var adopted = latePlay || scenario is "adopted" or "adopted-quality";
                Task StartReplacement()
                {
                    var request = service.PlayAsync("fixture-replacement", cancellationToken: stop.Token);
                    Check((bool)Field(service, "_playDrainPending")!, "The replacement did not enter the drain.");
                    return request;
                }
                Task play;
                // Publication uses the manager lock; native submission needs the player lock.
                lock (Field(service, "_playbackBusyLock")!)
                {
                    if (adopted)
                    {
                        wire.RemoveBurnIn(session.SessionId);
                        var guard = (SemaphoreSlim)Field(manager, "_replanGuard")!;
                        hold.SetResult();
                        Check(SpinWait.SpinUntil(() => guard.CurrentCount == 1, TimeSpan.FromSeconds(5)) &&
                            manager.CurrentSession is { IsSubtitleBurnedIn: false } && Equals(load, Field(service, "_mpvLoadBusyRevision")),
                            "Did not intercept the adopted Off plan before submission.");
                        if (scenario == "adopted-quality" || latePlay)
                        {
                            queued = service.SelectQualityAsync("720p");
                            Check(!queued.IsCompleted && !Equals(revision, Field(service, "_playbackBusyRevision")),
                                "Quality did not preempt the adopted plan.");
                            // Late play already has a barrier ahead of quality.
                            if (!latePlay) barrier = gate.WaitAsync(TimeSpan.FromSeconds(8));
                        }
                    }
                    play = latePlay ? Task.CompletedTask : StartReplacement();
                    if (barrier == null) stop.Cancel();
                }
                if (latePlay)
                {
                    Check(await barrier!, "The subtitle worker did not release the gate ahead of quality.");
                    try
                    {
                        await off.WaitAsync(TimeSpan.FromSeconds(5));
                        Check(!queued.IsCompleted && mpv.GetPropertyFlag("pause") && Equals(load, Field(service, "_mpvLoadBusyRevision")),
                            "Subtitle cleanup thawed the obsolete burn-in while quality was queued.");
                        play = StartReplacement();
                        stop.Cancel();
                        await play.WaitAsync(TimeSpan.FromSeconds(5));
                    }
                    finally { gate.Release(); }
                }
                else if (scenario == "adopted-quality")
                {
                    Check(await barrier!, "The queued switch did not drain.");
                    try
                    {
                        await queued.WaitAsync(TimeSpan.FromSeconds(5));
                        Check(!off.IsCompleted && !play.IsCompleted && !service.IsLoading && Equals(load, Field(service, "_mpvLoadBusyRevision")),
                            "The stale switch did not release its claim without loading.");
                        stop.Cancel();
                        await play.WaitAsync(TimeSpan.FromSeconds(5));
                    }
                    finally { gate.Release(); }
                }
                else if (barrier != null)
                {
                    if (scenario == "command-first")
                    {
                        await (Task)Call(service, "HandleWebSocketCommand", new WebSocketCommand
                        {
                            OriginSessionId = session.SessionId, Name = "stop", IssuedByKind = "admin",
                        })!;
                        await Until(() => Equals(Field(service, "_serverEndedSessionLeft"), session.SessionId),
                            3, "The command did not reach the player before the subtitle answer.");
                        Check(!off.IsCompleted && !play.IsCompleted, "The command did not race the held subtitle response.");
                    }
                    hold.TrySetResult();
                    Check(await barrier, "The subtitle worker did not release the replacement drain.");
                    try
                    {
                        if (scenario == "command-first")
                        {
                            await off.WaitAsync(TimeSpan.FromSeconds(5));
                            Check(manager.CurrentSessionEnded && mpv.IsPaused && service.IsPaused &&
                                mpv.GetPropertyFlag("pause"), "Subtitle cleanup resumed the administrator-stopped input.");
                        }
                        if (scenario == "ended")
                            await Until(() => Equals(Field(service, "_serverEndedSessionLeft"), session.SessionId),
                                3, "The final answer did not reach the player during the drain.");
                        Check(!play.IsCompleted && !(bool)Field(service, "_closing")! &&
                            !(bool)Field(service, "_prematureEofRecoveryActive")! && Equals(load, Field(service, "_mpvLoadBusyRevision")),
                            "The outgoing session closed the player or announced Reconnecting playback during replacement.");
                    }
                    finally { gate.Release(); }
                    await Task.WhenAll(off, play).WaitAsync(TimeSpan.FromSeconds(10));
                    await Until(() => service.ContentId == "fixture-replacement" && !service.IsLoading &&
                        (bool)Field(service, "_transportHasFirstOutput")!, 10, "The replacement did not play.");
                    Check(!notices.Contains("Reconnecting playback"), "The player announced recovery of the outgoing title.");
                    Check(wire.Starts == starts + 1 && !ReferenceEquals(service.Manager, manager) &&
                        (long)Field(service, "_playbackFileGeneration")! == file + 1 &&
                        (scenario != "ended" || wire.ReplanStatuses(session.SessionId).SequenceEqual([410])),
                        "The retiring session issued an extra load or start, or lost its final answer.");
                    return;
                }
                await play.WaitAsync(TimeSpan.FromSeconds(5));
                hold.TrySetResult();
                await Task.WhenAll(off, queued).WaitAsync(TimeSpan.FromSeconds(8));
                if (scenario == "ended")
                {
                    var toast = (FrameworkElement)root.FindName("ToastHost");
                    await Until(() => service.State == PlayerState.Idle && service.Manager == null &&
                        Descendants(toast).OfType<TextBlock>().Count(t => t.Text == "Playback ended") == 1,
                        5, "The retired subtitle choice swallowed the final response or duplicated the notice.");
                    Check(wire.ReplanStatuses(session.SessionId).SequenceEqual([410]) && wire.Starts == starts &&
                        Equals(load, Field(service, "_mpvLoadBusyRevision")), "The ended subtitle request restarted playback.");
                    return;
                }
                await Until(() => !service.IsLoading && !service.IsSwitchingContent && !service.IsQualitySwitchActive && !service.IsPaused && !mpv.IsPaused &&
                    Field(service, "_pendingSubtitlePreferenceOwner") == null, 10, scenario + ": abandoned switch retained busy or pause.");
                Check(ReferenceEquals(manager, service.Manager) && wire.Starts == starts &&
                    (adopted ? !Equals(load, Field(service, "_mpvLoadBusyRevision")) :
                        Equals(load, Field(service, "_mpvLoadBusyRevision")) && ReferenceEquals(session, manager.CurrentSession) &&
                        service.ActiveSubtitleServerIndex == 0), scenario + ": the surviving grant did not match native playback.");
            }
            finally
            {
                notice.GetRemoveMethod(true)!.Invoke(service, [record]);
                hold.TrySetResult();
                if (service.State != PlayerState.Idle || (bool)Field(service, "_closing")!) await service.CloseAsync();
            }
        }

        internal async Task CanceledPlayDuringSeekAsync()
        {
            var run = await BeginAsync("canceled-play-during-seek", hls: true, proxyNode: false, cut: false);
            Set(service, "_timelineOffsetSeconds", 5d);
            var hold = wire.HoldReplan(run.SessionId);
            try
            {
                service.SeekTo(1); // Before the exposed HLS window.
                await wire.ReplanHeld.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Check(service.IsLoading && service.IsSwitchingContent, "The held seek did not claim busy.");
                await CancelPlayInDrainAsync(run);
            }
            finally { hold.TrySetResult(); }

            Check(!service.IsLoading && !service.IsSwitchingContent && wire.Starts == run.Starts && run.Manager.SessionId == run.SessionId,
                "The canceled drain stranded or replaced the original session.");
            await PlayingAsync(run);
            service.SeekTo(15); // In the surviving window, native second 10.
            await Until(() => run.Mpv.Position >= 9.5, 3, "The surviving player rejected a subsequent seek.");
            await EndAsync(run);
        }

        internal async Task CanceledPlayDuringRecoveryAsync(bool pauseDuringStart = false)
        {
            var run = await BeginAsync("canceled-play-during-recovery", hls: false, proxyNode: false, cut: false);
            await Until(() => !run.Mpv.IsPaused && !service.IsPaused, 3, "Recovery must start while playing.");
            var position = run.Mpv.Position;
            var hold = wire.HoldNextStart();
            var recovery = (Task)Call(service, "RecoverInterruptedStreamAsync", position, "progress-reporting-failed", null)!;
            try
            {
                await wire.StartHeld.Task.WaitAsync(TimeSpan.FromSeconds(10));
                Check(service.IsLoading, "Recovery was not loading while the replacement start was held.");
                if (pauseDuringStart) service.SetPaused(true);
                await CancelPlayAsync(run);
                await CancelPlayInDrainAsync(run);
            }
            finally { hold.TrySetResult(); }

            await recovery.WaitAsync(TimeSpan.FromSeconds(10));
            await Until(() => Replaced(run), 10, "The canceled play stranded the recovery before native loading.");
            if (pauseDuringStart)
            {
                await Until(() => !service.IsLoading && (bool)Field(service, "_transportHasFirstOutput")!,
                    10, "The paused replacement did not finish loading.");
                Check(run.Mpv.IsPaused && service.IsPaused, "The canceled play lost the viewer's newer pause.");
                service.SetPaused(false);
            }
            await PlayingAsync(run);
            await Until(() => !service.IsLoading && !(bool)Field(service, "_switchingContent")! &&
                !(bool)Field(service, "_prematureEofRecoveryActive")!, 5, "The recovered player remained busy.");
            AssertOneReplacement(run, expected: Math.Max(0, position - 2), tolerance: 0.6);
            await EndAsync(run);
        }

        internal async Task CanceledPlayDuringNativeLoadAsync()
        {
            // Give the directly installed manager the shell cover owner normally created by PlayCoreAsync.
            Set(service, "_playbackCts", new CancellationTokenSource());
            var run = await BeginAsync("canceled-play-during-native-load", hls: false, proxyNode: false, cut: false);
            var cover = (FrameworkElement)root.FindName("LoadingOverlay");
            await Until(() => cover.Visibility == Visibility.Collapsed && !run.Mpv.IsPaused, 5, "Initial playback did not settle.");
            var position = run.Mpv.Position;
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            run.Media.HoldResponse("fixture-session-" + (run.Starts + 1), release.Task);
            // mpv dispatches these events serially. This subscriber runs after the player's
            // FILE_LOADED handler, before the event pump can dispatch PLAYBACK_RESTART.
            var afterLoad = new TaskCompletionSource<Task>(TaskCreationOptions.RunContinuationsAsynchronously);
            void Loaded() => afterLoad.TrySetResult(CancelPlayAsync(run));
            run.Mpv.FileLoaded += Loaded;
            try
            {
                var recovery = (Task)Call(service, "RecoverInterruptedStreamAsync", position, "progress-reporting-failed", null)!;
                await recovery.WaitAsync(TimeSpan.FromSeconds(10));
                await Until(() => cover.Visibility == Visibility.Visible && Field(service, "_fileLoadTimeoutCts") != null,
                    5, "The submitted replacement did not show its cover before FILE_LOADED.");
                await CancelPlayAsync(run);
                await CancelPlayInDrainAsync(run);
                release.TrySetResult();
                await afterLoad.Task.Unwrap().WaitAsync(TimeSpan.FromSeconds(10));
            }
            finally { release.TrySetResult(); run.Mpv.FileLoaded -= Loaded; }

            await Until(() => Replaced(run), 10, "The canceled play stranded the submitted replacement.");
            await PlayingAsync(run);
            await Until(() => !service.IsLoading && !service.IsSwitchingContent && Field(service, "_fileLoadTimeoutCts") == null &&
                cover.Visibility == Visibility.Collapsed, 5, "The recovered load retained its busy state or cover.");
            AssertOneReplacement(run, expected: Math.Max(0, position - 2), tolerance: 0.6);
            await EndAsync(run);
        }

        internal async Task CancelDuringInitialSubmissionAsync()
        {
            var freshness = (WatchDetailFreshness<WatchDetailResponse>)Field(service, "_watchDetailFreshness")!;
            var detail = await freshness.ReadAsync("fixture-episode", _ => Task.FromResult(WatchDetail()), CancellationToken.None);
            var starts = wire.Starts;
            var id = "fixture-session-" + (starts + 1);
            wire.NextPlan = new(Direct, origin);
            using var request = new CancellationTokenSource();
            // BeginOwnedMpvLoad retires the previous initializer synchronously after
            // claiming the native load, before creating its watchdog and freezing mpv.
            using var previousInit = new CancellationTokenSource();
            using var registration = previousInit.Token.Register(request.Cancel);
            Check(Field(service, "_loadedMediaInitCts") == null, "Previous initialization was still active.");
            Set(service, "_loadedMediaInitCts", previousInit);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            origin.HoldResponse(id, release.Task);
            try
            {
                await service.PlayAsync(detail.ContentId, fromStart: true, prefetchedWatchDetail: detail, cancellationToken: request.Token);
                Check(request.IsCancellationRequested && service.Manager?.SessionId == id &&
                    Field(service, "_fileLoadTimeoutCts") is CancellationTokenSource { IsCancellationRequested: false },
                    "Cancellation during submission retired the accepted load or its watchdog.");
            }
            finally { release.TrySetResult(); }

            var run = new Case("initial-submission-cancellation", service.Manager!, id, origin, (MpvPlayer)Field(service, "_mpv")!, wire.Starts);
            await PlayingAsync(run);
            var cover = (FrameworkElement)root.FindName("LoadingOverlay");
            await Until(() => !service.IsLoading && !service.IsSwitchingContent && Field(service, "_fileLoadTimeoutCts") == null &&
                cover.Visibility == Visibility.Collapsed, 5, "The accepted initial load retained its busy state or cover.");
            Check(wire.Starts == starts + 1 && service.Manager?.SessionId == id, "The initial load required a replacement.");
            await EndAsync(run);
        }

        /// <summary>The media fails first; the owned control check (progress or the recovery replan) answers 404.</summary>
        internal async Task MediaFirstAsync(string name, bool hls, bool proxyNode, MediaServer.Refusal refusal, string[]? replanAnswers = null)
        {
            var run = await BeginAsync(name, hls, proxyNode, cut: true);
            foreach (var answer in replanAnswers ?? Array.Empty<string>()) wire.QueueReplan(run.SessionId, answer);
            var clock = Stopwatch.StartNew();
            wire.Expire(run.SessionId);
            run.Media.Refuse(run.SessionId, refusal);

            await Until(() => wire.Starts > run.Starts, 30, name + ": no replacement started.");
            // Media first: three failed keepalive reports need at least 14 s after the expiry (one every 7 s).
            var startedAfter = clock.Elapsed.TotalSeconds;
            Check(startedAfter < 12, $"{name}: the replacement started {startedAfter:F1}s after the expiry, so it waited for the keepalive.");
            await Until(() => Replaced(run), 30, name + ": the expired session was not replaced.");
            await PlayingAsync(run);
            AssertOneReplacement(run, expected: CutSeconds - 2, tolerance: 1.6);
            Check(run.Media.LoadsAfterRefusal(run.SessionId) == 0, name + ": the expired session's URL was reopened.");
            var replans = wire.ReplanStatuses(run.SessionId);
            if (hls)
            {
                int[] expected = replanAnswers == null ? [404] : [503, 404];
                Check(replans.SequenceEqual(expected), $"{name}: the recovery replan answers were [{string.Join(",", replans)}], expected [{string.Join(",", expected)}].");
            }
            else
            {
                Check(replans.Length == 0, name + ": a direct expiry was replanned instead of checked.");
                Check(wire.ProgressStatuses(run.SessionId).Contains(404), name + ": the check before the reopen never asked.");
            }
            Program.Log($"PASS: {name}: one replacement at {StartPosition():F1}s, started {startedAfter:F1}s after the expiry, after a media {(int)refusal} and control [{string.Join(",", hls ? replans : wire.ProgressStatuses(run.SessionId))}]; still playing.");
            await EndAsync(run);
        }

        /// <summary>503 before a definite answer: the same attempt is reopened once, then the 404 replaces it.</summary>
        internal async Task DirectUnavailableThenMissingAsync()
        {
            const string name = "direct-503-reopen-then-404";
            var run = await BeginAsync(name, hls: false, proxyNode: false, cut: true);
            wire.Unavailable(run.SessionId);
            // The reopen reaches the server: by then the attempt has expired, and its media refuses the reopen.
            run.Media.OnReopen(run.SessionId, () =>
            {
                wire.Expire(run.SessionId);
                run.Media.Refuse(run.SessionId, MediaServer.Refusal.Gone);
            });
            run.Media.Refuse(run.SessionId, MediaServer.Refusal.Unavailable);

            await Until(() => Replaced(run), 45, name + ": the expired session was not replaced after the 503.");
            await PlayingAsync(run);
            AssertOneReplacement(run, expected: CutSeconds - 2, tolerance: 2.6);
            // One reopen of the same attempt (its reader asks for byte 0 once per mpv probe call); none after the 404
            // (AssertOneReplacement: no load of the old URL once a session request answered 404 or 410).
            Check(run.Media.ReopenSeen(run.SessionId), name + ": the 503 did not keep the same attempt for a reopen.");
            var statuses = wire.ProgressStatuses(run.SessionId);
            var unavailable = Array.IndexOf(statuses, 503);
            Check(unavailable >= 0 && Array.IndexOf(statuses, 404, unavailable) > unavailable, $"{name}: the checks answered [{string.Join(",", statuses)}].");
            Program.Log($"PASS: {name}: a 503 kept the attempt for one reopen; the 404 then replaced it once at {StartPosition():F1}s.");
            await EndAsync(run);
        }

        /// <summary>A typed final 410 on the owned check: the notice-and-close path, no new start, no reopen.</summary>
        internal async Task FinalEndAsync(string name, bool hls, string code, string notice, string? reason = null)
        {
            var run = await BeginAsync(name, hls, proxyNode: !hls, cut: true);
            var stops = wire.Stops;
            // HLS: only the recovery replan answers, so the leave provably comes from that check, not a keepalive report.
            if (reason != null) wire.EndReasons[run.SessionId] = reason;
            if (hls) wire.QueueReplan(run.SessionId, code);
            else wire.End(run.SessionId, code);
            run.Media.Refuse(run.SessionId, hls ? MediaServer.Refusal.NotFound : MediaServer.Refusal.Gone);

            await Until(() => service.State == PlayerState.Idle, 30, name + ": the final 410 did not leave the player.");
            var toast = (FrameworkElement)root.FindName("ToastHost");
            await Until(() => Descendants(toast).OfType<TextBlock>().Any(text => text.Text == notice), 3, name + ": the end's notice was not shown.");
            await Task.Delay(1500);
            Check(Descendants(toast).OfType<TextBlock>().Count(text => text.Text == notice) == 1,
                name + ": the session end must produce one toast.");
            Check(wire.Starts == run.Starts, name + ": the ended session started a new attempt.");
            Check(wire.Stops == stops, name + ": a stop was sent to the session the server had already ended.");
            Check(run.Media.LoadsAfterRefusal(run.SessionId) == 0, name + ": the ended session's URL was reopened.");
            Check(run.Manager.SessionId == null, name + ": the ended session was kept.");
            if (hls) Check(wire.ReplanStatuses(run.SessionId).SequenceEqual([410]), name + ": the recovery replan was not the check that answered 410.");
            else Check(wire.ProgressStatuses(run.SessionId).Contains(410), name + ": no session request answered 410.");
            run.Manager.Dispose();
            Program.Log($"PASS: {name}: left with \"{notice}\", no new start, no stop, no reopen.");
        }

        /// <summary>
        /// The media-first recovery owns the replacement; a keepalive failure for the same session during it, or one
        /// delivered only after it published the replacement, starts nothing more.
        /// </summary>
        internal async Task ConcurrentAndLateKeepaliveAsync()
        {
            const string name = "concurrent-and-late-keepalive";
            var run = await BeginAsync(name, hls: false, proxyNode: false, cut: true);
            var keepalive = (Action<string>)Delegate.CreateDelegate(typeof(Action<string>), service,
                typeof(PlayerService).GetMethod("OnProgressReportingFailed", Flags)!);
            var hold = wire.HoldNextStart();
            wire.Expire(run.SessionId);
            run.Media.Refuse(run.SessionId, MediaServer.Refusal.NotFound);
            await wire.StartHeld.Task.WaitAsync(TimeSpan.FromSeconds(30));

            // Raised by the manager's timer thread while the recovery is starting the replacement.
            await Task.Run(() => keepalive("Playback session lost contact with the server: fixture"));
            await Task.Delay(500);
            Check(wire.Starts == run.Starts, name + ": a keepalive failure during the recovery sent another start.");

            // Raised for the expired session, but its handler runs only after the recovery published the replacement.
            keepalive("Playback session lost contact with the server: fixture (late)");
            hold.TrySetResult();
            var gate = (SemaphoreSlim)Field(service, "_streamRecoveryGate")!;
            Check(SpinWait.SpinUntil(() => run.Manager.SessionId != run.SessionId && gate.CurrentCount == 1, TimeSpan.FromSeconds(20)),
                name + ": the recovery did not publish its replacement while the late handler waited.");
            await Task.Delay(2000);
            await Until(() => Replaced(run), 20, name + ": the replacement did not load.");
            await PlayingAsync(run);
            AssertOneReplacement(run, expected: CutSeconds - 2, tolerance: 1.6);
            Check(run.Media.LoadsAfterRefusal(run.SessionId) == 0, name + ": the expired session's URL was reopened.");
            Program.Log($"PASS: {name}: one replacement at {StartPosition():F1}s; two keepalive failures for the expired session started nothing more.");
            await EndAsync(run);
        }

        /// <summary>The recovery replan's 404 arrives after another operation already replaced the attempt.</summary>
        internal async Task StaleReplanAnswerAsync()
        {
            const string name = "hls-stale-answer";
            var run = await BeginAsync(name, hls: true, proxyNode: false, cut: true);
            var hold = wire.HoldReplan(run.SessionId);
            wire.Expire(run.SessionId);
            run.Media.Refuse(run.SessionId, MediaServer.Refusal.NotFound);
            await wire.ReplanHeld.Task.WaitAsync(TimeSpan.FromSeconds(30));

            // A version switch or the viewer's Retry replaced the attempt meanwhile.
            var other = await run.Manager.StartReplacementSessionAsync(42, 10);
            hold.TrySetResult();
            await Until(() => wire.ReplanStatuses(run.SessionId).Contains(404), 10, name + ": the held replan was never answered.");
            await Task.Delay(2000);
            Check(wire.Starts == run.Starts + 1, $"{name}: {wire.Starts - run.Starts} starts; a late answer for the replaced attempt started another.");
            Check(Field(service, "_playbackTerminalState") == null, name + ": a late answer for the replaced attempt showed the error screen.");
            Check(run.Manager.SessionId == other.SessionId && !run.Manager.CurrentSessionMissing, name + ": the late answer marked the replacement.");
            Check(run.Media.LoadsAfterRefusal(run.SessionId) == 0, name + ": the expired session's URL was reopened.");
            Program.Log($"PASS: {name}: a 404 for an attempt already replaced by {other.SessionId} started nothing and showed no error.");
            await EndAsync(run);
        }

        internal async Task InteractiveEndAsync()
        {
            var run = await BeginAsync("quality-410", hls: false, proxyNode: false, cut: false);
            wire.QueueReplan(run.SessionId, "playback_session_ended");
            await service.SelectQualityAsync("720p");
            Check(wire.ReplanStatuses(run.SessionId).SequenceEqual(new[] { 410 }), "Expected a single final quality replan.");
            Check(service.ErrorMessage == null && Field(service, "_playbackTerminalState") == null &&
                !service.IsQualitySwitchActive && !service.IsLoading,
                "A final quality response showed a switch error or retained the busy state.");
            var toast = (FrameworkElement)root.FindName("ToastHost");
            await Until(() => service.State == PlayerState.Idle && Descendants(toast).OfType<TextBlock>()
                .Count(text => text.Text == "Playback ended") == 1, 5, "The final quality response did not leave with one notice.");
            Check(wire.Starts == run.Starts, "A final quality response started recovery.");
            run.Manager.Dispose();
        }

        // Hold the UI continuation until the manager has recorded the 410, leaving
        // OnPlaybackSessionEnded queued so close cannot mask a second error.
        private void EndBeforeDispatch(PlaybackManager manager, string id, double position)
        {
            wire.End(id, "playback_session_ended");
            try
            {
                Task.Run(() => manager.ReportProgressNowAsync(position, isPaused: false))
                    .WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
            }
            catch (PlaybackSessionEndedException) { }
        }

        internal async Task ReplacementRefinementEndAsync(bool closeFirst)
        {
            var toast = (FrameworkElement)root.FindName("ToastHost");
            await Until(() => !Descendants(toast).OfType<TextBlock>().Any(text => text.Text == "Playback ended"),
                8, "The previous end notice did not expire.");
            var run = await BeginAsync("replacement-refinement-end", hls: false, proxyNode: false, cut: false);
            var load = Field(service, "_mpvLoadBusyRevision");
            run.Manager.RecordLocalSubtitleSelection(null);
            var id = "fixture-session-" + (run.Starts + 1);
            wire.NextPlan = new(Hls, origin, BurnIn: true);
            var hold = wire.HoldReplan(id);
            wire.QueueReplan(id, "unavailable");
            try
            {
                var recovery = Task.Run(() => (Task)Call(service, "RecoverInterruptedStreamAsync",
                    run.Mpv.Position, "progress-reporting-failed", null)!);
                await wire.ReplanHeld.Task.WaitAsync(TimeSpan.FromSeconds(10));
                EndBeforeDispatch(run.Manager, id, 0);
                Check(run.Manager.CurrentSessionEnded && wire.ProgressStatuses(id).Contains(410), "The replacement did not end during refinement.");
                if (closeFirst)
                {
                    // The directly installed manager has no playback token to cancel the held 503.
                    await Until(() => service.State == PlayerState.Idle && service.Manager == null &&
                        run.Manager.SessionId == null && !(bool)Field(service, "_closing")!,
                        5, "The 410 did not finish closing before the refinement failed.");
                    Check(!recovery.IsCompleted, "The refinement did not outlive close.");
                }
                hold.SetResult();
                recovery.WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult();
                Check(wire.ReplanStatuses(id).SequenceEqual([503]) && service.ErrorMessage == null &&
                    Field(service, "_playbackTerminalState") == null && Equals(load, Field(service, "_mpvLoadBusyRevision")),
                    "A failed subtitle refinement showed a recovery error or loaded the ended replacement.");
                await Until(() => service.State == PlayerState.Idle && Descendants(toast).OfType<TextBlock>()
                    .Count(text => text.Text == "Playback ended") == 1, 5, "The ended replacement did not leave with one notice.");
                Check(wire.Starts == run.Starts + 1, "Recovery restarted the ended replacement.");
            }
            finally { hold.TrySetResult(); }
        }

        internal async Task AudiobookPreparationEndAsync()
        {
            var freshness = (WatchDetailFreshness<WatchDetailResponse>)Field(service, "_watchDetailFreshness")!;
            var detail = await freshness.ReadAsync("fixture-book", _ => Task.FromResult(new WatchDetailResponse
            {
                ContentId = "fixture-book", Type = "audiobook",
                Versions = [new() { FileId = 41, Duration = 3600, CodecAudio = "aac" },
                    new() { FileId = 42, Duration = 1200, CodecAudio = "aac" }],
            }), CancellationToken.None);
            var load = Field(service, "_mpvLoadBusyRevision");
            var id = "fixture-session-" + (wire.Starts + 1);
            var saves = wire.SyncBodies.Count; // Earlier cases in this run save audiobook progress too.
            wire.NextPlan = new(Direct, origin, SourceStart: 600);
            // SessionStarted runs after adoption but before the first native load.
            void End(string session) => EndBeforeDispatch(service.Manager!, session, 600);
            service.SessionStarted += End;
            try { await service.PlayAsync(detail.ContentId, startPositionOverride: 4200, prefetchedWatchDetail: detail); }
            finally { service.SessionStarted -= End; }
            await Until(() => service.Manager == null && !service.IsLoading, 5, "The ended audiobook did not close.");
            Check(StartPosition() == 600 && wire.ProgressStatuses(id).Contains(410) && Equals(load, Field(service, "_mpvLoadBusyRevision")),
                "The audiobook did not end before loading its resumed second part.");
            using var sync = JsonDocument.Parse(wire.SyncBodies.Skip(saves).Single());
            var item = sync.RootElement.GetProperty("items")[0];
            Check(item.GetProperty("media_item_id").GetString() == detail.ContentId && item.GetProperty("force_overwrite").GetBoolean() &&
                item.GetProperty("position_ms").GetInt64() == 4200000 && item.GetProperty("duration_ms").GetInt64() == 4800000,
                "The final audiobook write lost the accepted position within the second part.");
        }

        internal async Task AudiobookRecoveryEndAsync()
        {
            var freshness = (WatchDetailFreshness<WatchDetailResponse>)Field(service, "_watchDetailFreshness")!;
            var detail = await freshness.ReadAsync("fixture-book", _ => Task.FromResult(new WatchDetailResponse
            {
                ContentId = "fixture-book", Type = "audiobook",
                Versions = [new() { FileId = 41, Duration = 300, CodecAudio = "aac" },
                    new() { FileId = 42, Duration = 1200, CodecAudio = "aac" }],
            }), CancellationToken.None);
            // Start within the short WAV, then simulate a keepalive failure at book second 900.
            wire.NextPlan = new(Direct, origin, SourceStart: 1);
            await service.PlayAsync(detail.ContentId, startPositionOverride: 301, prefetchedWatchDetail: detail);
            await Until(() => (bool)Field(service, "_transportHasFirstOutput")!, 10, "The second part never produced output.");
            var load = Field(service, "_mpvLoadBusyRevision");
            var id = "fixture-session-" + (wire.Starts + 1);
            var saves = wire.SyncBodies.Count;
            wire.NextPlan = new(Direct, origin, SourceStart: 598);
            void End(string session) => EndBeforeDispatch(service.Manager!, session, StartPosition());
            service.SessionStarted += End;
            try { await (Task)Call(service, "RecoverInterruptedStreamAsync", 900d, "progress-reporting-failed", null)!; }
            finally { service.SessionStarted -= End; }
            await Until(() => service.Manager == null && service.State == PlayerState.Idle && wire.SyncBodies.Count > saves,
                5, "The ended audiobook replacement did not close and save.");
            using var start = JsonDocument.Parse(wire.StartBodies.Last());
            Check(start.RootElement.GetProperty("file_id").GetString() == "42" && StartPosition() == 598 &&
                start.RootElement.GetProperty("progress_persistence").GetString() == "client" &&
                wire.ProgressStatuses(id).Contains(410) && Equals(load, Field(service, "_mpvLoadBusyRevision")),
                "Recovery did not start at part second 598 and end before native loading.");
            using var sync = JsonDocument.Parse(wire.SyncBodies.Last());
            var item = sync.RootElement.GetProperty("items")[0];
            Check(item.GetProperty("media_item_id").GetString() == detail.ContentId && item.GetProperty("force_overwrite").GetBoolean() &&
                item.GetProperty("position_ms").GetInt64() == 898000 && item.GetProperty("duration_ms").GetInt64() == 1500000,
                "The final recovery save did not add the audiobook part offset exactly once.");
        }

        private async Task<WatchDetailResponse> BeginBookAsync()
        {
            var freshness = (WatchDetailFreshness<WatchDetailResponse>)Field(service, "_watchDetailFreshness")!;
            var book = await freshness.ReadAsync("fixture-book", _ => Task.FromResult(new WatchDetailResponse
            {
                ContentId = "fixture-book", Type = "audiobook",
                Versions = [new() { FileId = 41, Duration = 300, CodecAudio = "aac" },
                    new() { FileId = 42, Duration = 1200, CodecAudio = "aac" }],
            }), CancellationToken.None);
            wire.NextPlan = new(Direct, origin, FileId: 41);
            await service.PlayAsync(book.ContentId, fromStart: true, prefetchedWatchDetail: book);
            await Until(() => !service.IsLoading && service.ActiveMediaFileId == 41 && (bool)Field(service, "_transportHasFirstOutput")!,
                10, "The first audiobook part did not load.");
            return book;
        }

        internal async Task StoppedAudiobookAsync()
        {
            await BeginBookAsync();
            var manager = service.Manager!;
            var mpv = service.Mpv!;
            await Until(() => !mpv.IsPaused, 3, "The book did not start playing.");
            var drain = (SemaphoreSlim)Field(service, "_transportRestartGate")!;
            await drain.WaitAsync();
            var replacement = service.PlayAsync("fixture-episode", fromStart: true);
            try
            {
                await Until(() => (bool)Field(service, "_playDrainPending")!, 3, "Replacement did not enter the drain.");
                await (Task)Call(service, "HandleWebSocketCommand", new WebSocketCommand
                {
                    OriginSessionId = manager.SessionId!, Name = "stop", IssuedByKind = "admin",
                })!;
                await Until(() => manager.CurrentSessionEnded && mpv.IsPaused, 3, "The command did not pause the book.");
                var seek = Field(service, "_audiobookSeekRevision");
                Set(service, "_audiobookPausedAt", DateTimeOffset.UtcNow.AddMinutes(-2));
                service.ToggleAudiobookPlayback();
                Check(!replacement.IsCompleted && mpv.GetPropertyFlag("pause") && Equals(seek, Field(service, "_audiobookSeekRevision")),
                    "Listening controls resumed or rewound the administrator-stopped book.");
            }
            finally { drain.Release(); }
            await replacement.WaitAsync(TimeSpan.FromSeconds(10));
            await Until(() => service.ContentId == "fixture-episode" && !service.IsLoading && service.Mpv?.IsPaused == false,
                10, "The administrator stop affected the replacement.");
            await service.CloseAsync();
        }

        internal async Task DelayedAudiobookContinuationAsync(bool viewerFirst = false, bool decline = false,
            bool overlap = false, bool sleep = false, bool acceptedBetween = false, string? sleepDuring = null, bool resumeThenPause = false)
        {
            var book = await BeginBookAsync();
            var starts = wire.Starts;
            Task ContinuePart()
            {
                var seek = (long)Field(service, "_audiobookSeekRevision")! + 1;
                Set(service, "_audiobookSeekRevision", seek);
                return (Task)Call(service, "ContinueAudiobookPartAsync", book.ContentId, 42, 300d, seek)!;
            }
            if (viewerFirst)
            {
                var confirm = typeof(PlayerService).GetProperty("ConfirmSoloPlayback", Flags)!;
                var original = confirm.GetValue(service);
                var answer = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                Func<bool>? current = null;
                var acceptNext = acceptedBetween;
                confirm.SetValue(service, (Func<CancellationToken, Func<bool>, Task<bool>>)((_, owns) =>
                {
                    if (overlap && current != null)
                    {
                        var accept = acceptNext;
                        acceptNext = false;
                        return Task.FromResult(accept);
                    }
                    current = owns;
                    return answer.Task;
                }));
                try
                {
                    var pending = service.PlayAsync("fixture-episode", fromStart: true);
                    Check(current?.Invoke() == true && !pending.IsCompleted, "Viewer confirmation was not held.");
                    var saves = wire.SyncBodies.Count;
                    await ContinuePart().WaitAsync(TimeSpan.FromSeconds(5));
                    Check(wire.SyncBodies.Count > saves && current?.Invoke() == true && wire.Starts == starts && !service.IsSwitchingContent,
                        "Audiobook EOF retired the pending confirmation or skipped the progress save.");
                    if (acceptedBetween)
                    {
                        var drain = (SemaphoreSlim)Field(service, "_transportRestartGate")!;
                        await drain.WaitAsync();
                        var accepted = service.PlayAsync("fixture-selected", fromStart: true);
                        try
                        {
                            await Until(() => (bool)Field(service, "_playDrainPending")!, 3, "Accepted start did not enter the drain.");
                            var reserved = Field(service, "_viewerPlayReservation");
                            await service.PlayAsync("fixture-other", fromStart: true).WaitAsync(TimeSpan.FromSeconds(5));
                            answer.SetResult(false);
                            await pending.WaitAsync(TimeSpan.FromSeconds(5));
                            await Task.Delay(250); // Let the deferred boundary observe both answers.
                            Check(!accepted.IsCompleted && ReferenceEquals(reserved, Field(service, "_viewerPlayReservation")),
                                "A later decline let EOF cancel the accepted start.");
                        }
                        finally { drain.Release(); }
                        await accepted.WaitAsync(TimeSpan.FromSeconds(10));
                        await Until(() => !service.IsLoading && service.ContentId == "fixture-selected", 10, "The selected title did not load.");
                        Check(wire.Starts == starts + 1 && !service.IsAudiobook, "An extra audiobook part started after the decline.");
                        return;
                    }
                    if (overlap)
                    {
                        await service.PlayAsync("fixture-other", fromStart: true).WaitAsync(TimeSpan.FromSeconds(5));
                        Check(current?.Invoke() == false && !pending.IsCompleted && wire.Starts == starts,
                            "The second declined request did not supersede the held confirmation.");
                    }
                    if (sleep)
                    {
                        service.SetAudiobookSleepTimer(TimeSpan.FromMilliseconds(100), null);
                        await Until(() => service.AudiobookSleepDeadline == null && service.IsPaused, 5,
                            "The time-based sleep timer did not pause the book during confirmation.");
                    }
                    if (sleepDuring != null)
                    {
                        var id = "fixture-session-" + (starts + 1);
                        var unblock = sleepDuring == "start" ? wire.HoldNextStart() : new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                        if (sleepDuring == "native") origin.HoldResponse(id, unblock.Task);
                        try
                        {
                            answer.SetResult(false);
                            await pending.WaitAsync(TimeSpan.FromSeconds(5));
                            if (sleepDuring == "start") await wire.StartHeld.Task.WaitAsync(TimeSpan.FromSeconds(5));
                            else await Until(() => service.Manager?.SessionId == id && Field(service, "_fileLoadTimeoutCts") != null,
                                5, "The second part did not submit its native load.");
                            service.SetAudiobookSleepTimer(TimeSpan.FromMilliseconds(100), null);
                            await Until(() => service.AudiobookSleepDeadline == null, 5, "Sleep did not expire during " + sleepDuring);
                            if (resumeThenPause)
                            {
                                // Both listening surfaces use this toggle. Keep FILE_LOADED blocked for both taps.
                                var mpv = service.Mpv!;
                                await Until(() => mpv.IsPaused, 3, "Sleep did not pause the loading part.");
                                service.ToggleAudiobookPlayback();
                                await Until(() => !mpv.IsPaused, 3, "The listener could not resume the loading part.");
                                service.ToggleAudiobookPlayback();
                                await Until(() => mpv.IsPaused, 3, "The listener could not pause the loading part again.");
                            }
                        }
                        finally { unblock.TrySetResult(); }
                        await Until(() => service.Manager?.SessionId == id && !service.IsLoading && service.ActiveMediaFileId == 42,
                            10, "The automatic part did not finish loading after sleep expiry.");
                        Check(service.IsPaused && service.Mpv!.GetPropertyFlag("pause") && wire.Starts == starts + 1,
                            "The automatic part resumed after sleep expired during " + sleepDuring);
                        confirm.SetValue(service, original);
                        await service.PlayAsync("fixture-episode", fromStart: true);
                        await Until(() => service.ContentId == "fixture-episode" && !service.IsLoading && service.Mpv?.IsPaused == false,
                            10, "An independent viewer start inherited the sleep stop.");
                        return;
                    }
                    answer.SetResult(!decline);
                    await pending.WaitAsync(TimeSpan.FromSeconds(10));
                    if (sleep)
                    {
                        await Task.Delay(500);
                        Check(current?.Invoke() == true && wire.Starts == starts && service.ActiveMediaFileId == 41 &&
                            service.IsPaused && service.Mpv?.IsPaused == true, "Declining restarted the book after sleep expiry.");
                        return;
                    }
                    if (decline)
                    {
                        await Until(() => !service.IsLoading && service.ActiveMediaFileId == 42 &&
                            (bool)Field(service, "_transportHasFirstOutput")!, 10, "Declining the viewer start lost the part boundary.");
                        Check(service.IsAudiobook && service.ContentId == book.ContentId && wire.Starts == starts + 1 && StartPosition() == 0,
                            "Declining the viewer start did not continue the book exactly once at the next part.");
                        return;
                    }
                    await Until(() => !service.IsLoading && service.ContentId == "fixture-episode", 10, "The confirmed title did not load.");
                    Check(wire.Starts == starts + 1 && !service.IsAudiobook, "An automatic part displaced the confirmed title.");
                }
                finally { answer.TrySetResult(false); confirm.SetValue(service, original); await service.CloseAsync(); }
                return;
            }
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            wire.BeforeSync = ct => { held.TrySetResult(); return release.Task.WaitAsync(ct); };
            var continuation = ContinuePart();
            // Reserve a same-authority viewer start without changing the active manager yet.
            var gate = (SemaphoreSlim)Field(service, "_authoritySwitchGate")!;
            await gate.WaitAsync();
            Task viewer;
            try
            {
                await held.Task.WaitAsync(TimeSpan.FromSeconds(5));
                var previous = Field(service, "_viewerPlayReservation");
                viewer = service.PlayAsync("fixture-episode", fromStart: true, expectedIdentityContext: api.CaptureIdentityContext());
                await Until(() => !ReferenceEquals(previous, Field(service, "_viewerPlayReservation")), 5, "Viewer did not reserve playback.");
                var reservation = Field(service, "_viewerPlayReservation");
                release.SetResult();
                await continuation.WaitAsync(TimeSpan.FromSeconds(5));
                Check(!viewer.IsCompleted && ReferenceEquals(reservation, Field(service, "_viewerPlayReservation")) &&
                    wire.Starts == starts && !service.IsSwitchingContent, "The delayed part displaced the viewer's reservation or retained busy.");
            }
            finally { wire.BeforeSync = null; release.TrySetResult(); gate.Release(); }
            await viewer.WaitAsync(TimeSpan.FromSeconds(10));
            await Until(() => !service.IsLoading && service.ContentId == "fixture-episode", 10, "The viewer's title did not load.");
            Check(wire.Starts == starts + 1 && !service.IsAudiobook, "An extra audiobook part started.");
            await service.CloseAsync();
        }

        private sealed class RoomServices(IServiceProvider services, WatchTogetherCoordinator coordinator) : IServiceProvider
        {
            public object? GetService(Type type) => type == typeof(WatchTogetherCoordinator) ? coordinator : services.GetService(type);
        }

        internal async Task PreparationEndAsync(bool progress, bool room = false, bool attach = false)
        {
            var toast = (FrameworkElement)root.FindName("ToastHost");
            var message = progress || room || attach ? "Playback ended" : "Playback stopped because it was paused for too long.";
            var slot = typeof(App).GetField("_services", BindingFlags.Static | BindingFlags.NonPublic)!;
            WatchTogetherCoordinator? coordinator = null;
            if (room || attach)
            {
                await Until(() => !Descendants(toast).OfType<TextBlock>().Any(text => text.Text == message), 8, "Previous end notice did not expire.");
                Check(service.State == PlayerState.Idle, "Room preparation must begin from Idle.");
                if (room) service.SetWatchTogetherPlayback(true);
            }
            var starts = wire.Starts;
            var stops = wire.Stops;
            var load = Field(service, "_mpvLoadBusyRevision");
            var id = "fixture-session-" + (starts + 1);
            wire.NextPlan = new(Hls, origin, BurnIn: true);
            var hold = wire.HoldReplan(id);
            try
            {
                var freshness = (WatchDetailFreshness<WatchDetailResponse>)Field(service, "_watchDetailFreshness")!;
                var detail = await freshness.ReadAsync("fixture-episode", _ => Task.FromResult(WatchDetail()), CancellationToken.None);
                // Off requires a track_change before the burned-in start can load.
                var play = service.PlayAsync(detail.ContentId, fromStart: true, subtitleSelection: -1, prefetchedWatchDetail: detail,
                    roomPlayback: room);
                await wire.ReplanHeld.Task.WaitAsync(TimeSpan.FromSeconds(10));
                Check(service.State == PlayerState.Idle && service.IsLoading && service.IsWatchTogetherPlayback == room,
                    "The held replan was not part of the expected initial preparation.");
                if (attach)
                {
                    coordinator = new WatchTogetherCoordinator(service);
                    slot.SetValue(null, new RoomServices(provider, coordinator));
                    coordinator.SetActiveRoom(new WatchTogetherRoomViewModel(provider.GetRequiredService<PlaybackApi>(), api)
                    {
                        RoomId = "matching-room",
                        Room = new() { RoomId = "matching-room", Phase = "playing", SelectedContentId = detail.ContentId,
                            SelectedFileId = 42, SelectionRevision = 1 },
                    });
                    Check(service.IsWatchTogetherPlayback && Equals(Field(coordinator, "_attachedSessionId"), id),
                        "The matching room did not attach to the held solo session.");
                }
                if (progress)
                {
                    wire.End(id, "playback_session_ended");
                    // The first periodic report must cancel the held request without our releasing it.
                }
                else
                {
                    wire.QueueReplan(id, room || attach ? "playback_session_ended" : "playback_session_paused_timeout");
                    hold.SetResult();
                }
                await play.WaitAsync(TimeSpan.FromSeconds(10));
                await Until(() => service.Manager == null && !service.IsLoading &&
                    Descendants(toast).OfType<TextBlock>().Count(text => text.Text == message) == 1,
                    5, "The ended preparation did not close with one notice.");
                Check((progress ? wire.ProgressStatuses(id) : wire.ReplanStatuses(id)).Contains(410), "No final preparation response.");
                Check(service.State == PlayerState.Idle && Equals(load, Field(service, "_mpvLoadBusyRevision")) &&
                    wire.Starts == starts + 1 && wire.Stops == stops, "An ended preparation loaded, restarted or stopped media.");
                if (room || attach)
                {
                    if (coordinator != null) Check(Field(coordinator, "_attachedSessionId") == null, "The room retained the ended session.");
                    var routed = false;
                    void OnTransport(string action, double position, bool paused) => routed = true;
                    service.RoomTransportRequested += OnTransport;
                    try { service.RequestUserPauseToggle(); }
                    finally { service.RoomTransportRequested -= OnTransport; }
                    Check(!service.IsWatchTogetherPlayback && !routed, "An ended preparation retained room transport ownership.");
                }
            }
            finally
            {
                hold.TrySetResult();
                if (coordinator != null)
                {
                    slot.SetValue(null, provider);
                    coordinator.ClearActiveRoom();
                }
            }
        }

        internal async Task AdminStopRaceAsync(bool progressFirst, bool holdAck = false, bool delayedFrame = false)
        {
            var toast = (FrameworkElement)root.FindName("ToastHost");
            const string message = "An administrator ended this playback session.";
            const string generic = "Playback ended";
            await Until(() => !Descendants(toast).OfType<TextBlock>().Any(text =>
                text.Text.StartsWith(message, StringComparison.Ordinal)), 8, "The previous admin toast did not expire.");
            string name = delayedFrame ? "admin-delayed-frame" : holdAck ? "admin-ack-pending" : progressFirst ? "admin-progress-first" : "admin-command-first";
            var run = await BeginAsync(name, hls: false, proxyNode: false, cut: false);
            Call(service, "ConnectWebSocket");
            var socket = (PlaybackWebSocket)Field(service, "_webSocket")!;
            Check(socket.SessionId == run.SessionId, "The control socket does not own the active session.");
            var ack = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Task Stop(PlaybackWebSocket source, bool blockAck = false)
            {
                var json = JsonSerializer.Serialize(new
                {
                    type = "command", command_id = Guid.NewGuid().ToString(), session_id = source.SessionId,
                    name = "terminate", issued_by = new { kind = "admin" }, reason = "Synthetic maintenance", payload = new { },
                });
                Func<object, Task> send = frame => blockAck && frame is Dictionary<string, object> fields &&
                    Equals(fields["type"], "ack") ? ack.Task : Task.CompletedTask;
                return (Task)Call(source, "HandleMessage", json, send)!;
            }
            using var retired = new PlaybackWebSocket(api, provider.GetRequiredService<PlaybackApi>(), "retired-session");
            retired.CommandReceived += (Func<WebSocketCommand, Task<CommandResult>>)Field(socket, "CommandReceived")!;
            await Stop(retired);
            await Task.Delay(200);
            Check(service.State != PlayerState.Idle && !Descendants(toast).OfType<TextBlock>()
                .Any(text => text.Text.Contains("Synthetic maintenance")), "A retired control socket stopped its replacement.");
            var pending = holdAck ? Stop(socket, blockAck: true) : null;
            if (pending != null) Check(!pending.IsCompleted, "The command acknowledgement was not held.");
            if (!progressFirst) await Stop(socket);
            // The pinned server can send a generic 410 with the detail only on the lane.
            if (!holdAck && !delayedFrame) wire.EndReasons[run.SessionId] = "admin";
            wire.End(run.SessionId, "playback_session_ended");
            try { await run.Manager.ReportProgressNowAsync(run.Mpv.Position, isPaused: false); }
            catch (PlaybackSessionEndedException) { }
            Check(wire.ProgressStatuses(run.SessionId).Contains(410), name + ": no racing 410.");
            if (progressFirst)
            {
                await Until(() => Descendants(toast).OfType<TextBlock>().Any(text => text.Text == (holdAck || delayedFrame ? generic : message)),
                    3, "The initial administrator notice did not appear before the command.");
                await Until(() => service.State == PlayerState.Idle, 3, "The player waited for the command before closing.");
                if (delayedFrame)
                {
                    await Task.Delay(2500);
                    Check(Field(socket, "CommandReceived") != null && Descendants(toast).OfType<TextBlock>().Any(text => text.Text == generic),
                        "The socket stopped listening before the generic notice expired.");
                }
                if (pending == null) await Stop(socket);
                else
                {
                    await Until(() => Field(socket, "CommandReceived") == null, 3, "The retired socket was not released.");
                    ack.SetException(new IOException("Synthetic disconnect during acknowledgement"));
                    await pending;
                }
            }
            await Until(() => service.State == PlayerState.Idle, 15, "The administrator stop did not leave the player.");
            await Until(() => Descendants(toast).OfType<TextBlock>().Any(text => text.Text == message + " Synthetic maintenance"),
                3, "The administrator reason did not survive the command and progress race.");
            if (progressFirst) await Until(() => Field(socket, "CommandReceived") == null, 1, "The detailed notice retained the socket.");
            await Task.Delay(200);
            Check(Descendants(toast).OfType<TextBlock>().Count(text => text.Text == generic || text.Text.StartsWith(message, StringComparison.Ordinal)) == 1,
                "The stop command and progress answer showed duplicate notices.");
            run.Manager.Dispose();
            Program.Log($"PASS: {name}: a retired socket cannot close its replacement and a racing admin stop retains one notice.");
        }

        internal async Task PreparedRetirementAsync()
        {
            var run = await BeginAsync("prepared-retirement", hls: false, proxyNode: false, cut: false, preparedRoom: true);
            Set(service, "_timelineOffsetSeconds", 12d);
            var updates = new List<PlaybackProgressUpdated>();
            WeakReferenceMessenger.Default.Register<PlaybackProgressUpdated>(updates, (_, update) => updates.Add(update));
            try
            {
                // Switch on the UI thread before the queued session-end handler gets a turn.
                var position = typeof(PlayerService).GetProperty("CurrentMediaPosition", Flags | BindingFlags.Public)!;
                Check(run.Manager.RoomPreparationPending && (double)position.GetValue(service)! > 0,
                    "The outgoing room session did not have an unpublished positive anchor.");
                run.Manager.ReportServerEnd(run.SessionId, PlaybackSessionEndReason.Ended);
                var play = service.PlayAsync("fixture-successor", fromStart: true);
                Check(run.Manager.SessionId == null, "The ended preparation did not retire synchronously.");
                await play;
                Check(service.ContentId == "fixture-successor" && wire.Starts == run.Starts + 1 &&
                    updates.Count == 0 && wire.ProgressStatuses(run.SessionId).Length == 0,
                    "Switching away from an ended preparation published its unwatched anchor.");
            }
            finally { WeakReferenceMessenger.Default.UnregisterAll(updates); await EndAsync(run); }
        }

        internal async Task SoloAdmissionAsync()
        {
            var confirm = typeof(PlayerService).GetProperty("ConfirmSoloPlayback", Flags)!;
            var original = confirm.GetValue(service);
            var first = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var second = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var reads = 0;
            Func<bool>? ownsFirst = null;
            Task<bool> ReadHistory(CancellationToken ct, Func<bool> current)
            {
                if (++reads == 1) { ownsFirst = current; return first.Task; }
                if (reads == 2) return second.Task;
                return Task.FromResult(false); // A qualifying recent party; the viewer declines.
            }
            confirm.SetValue(service, (Func<CancellationToken, Func<bool>, Task<bool>>)ReadHistory);
            try
            {
                var starts = wire.Starts;
                var identity = api.CaptureIdentityContext();
                var older = service.PlayAsync("fixture-older", expectedIdentityContext: identity);
                await service.PlayAsync("canceled", cancellationToken: new CancellationToken(true));
                await service.StartShuffleAsync(new("library", "7"), new CancellationToken(true));
                Check(reads == 1 && ownsFirst?.Invoke() == true, "A pre-canceled start retired the pending confirmation.");
                var newer = service.PlayAsync("fixture-episode", expectedIdentityContext: identity);
                Check(reads == 2 && ownsFirst?.Invoke() == false, "The older confirmation still had leave authority.");
                second.SetResult(true);
                await newer;
                first.SetResult(true);
                await older;
                await Until(() => !service.IsLoading && service.ContentId == "fixture-episode", 10, "The latest play did not load.");
                Check(wire.Starts == starts + 1, "A late history read submitted the older selection.");

                var manager = service.Manager!;
                service.SetNextEpisodeHint("fixture-episode", "fixture-next", "Next", null, null, null);
                await service.StartShuffleAsync(new("library", "7"));
                Check(reads == 3 && !service.IsShufflePlayback && service.NextEpisodeContentId == "fixture-next" &&
                    ReferenceEquals(manager, service.Manager), "Declining shuffle changed the playing title or its next episode.");
                var controller = (ShufflePlaybackController)typeof(PlayerService).GetProperty("ShuffleController", Flags)!.GetValue(service)!;
                controller.Attach("original-shuffle");
                await service.StartShuffleAsync(new("library", "8"));
                Check(reads == 4 && wire.ShuffleCreates == 0 && service.ActiveShuffleId == "original-shuffle",
                    "A declined shuffle replaced the existing navigation state.");

                var detail = manager.WatchDetail!;
                detail.PlaybackVariants = [new() { Parts = [new() { PartIndex = 1, Versions = detail.Versions },
                    new() { PartIndex = 2, DefaultFileId = 43 }] }];
                var next = PlaybackPartSequence.NextFileId(detail, service.ActiveMediaFileId);
                Check(next == 43, "The fixture has no next video part.");
                wire.NextPlan = new(Direct, origin, FileId: 43);
                await (Task)Call(service, "ContinueVideoPartAsync", detail.ContentId, next.GetValueOrDefault())!;
                await Until(() => !service.IsSwitchingContent && service.ActiveMediaFileId == 43, 10, "The part boundary stranded playback.");
                Check(reads == 4 && service.ActiveShuffleId == "original-shuffle" && wire.Starts == starts + 2,
                    "Automatic continuation prompted for solo playback or lost its shuffle.");

                ((CancellationTokenSource)Field(service, "_authorityLifetimeCts")!).Cancel();
                try { await (Task)Call(service, "ContinueVideoPartAsync", detail.ContentId, 44)!; }
                catch (OperationCanceledException) { }
                Check(!service.IsSwitchingContent && wire.Starts == starts + 2, "An abandoned part retained its switching claim.");
            }
            finally
            {
                first.TrySetResult(false); second.TrySetResult(false);
                confirm.SetValue(service, original);
                await service.CloseAsync();
            }
        }

        private static WatchDetailResponse WatchDetail(int? audiobookDuration = null) => new()
        {
            ContentId = "fixture-episode", Type = audiobookDuration.HasValue ? "audiobook" : "episode",
            Versions = [new() { FileId = 42, Duration = audiobookDuration ?? 1200, Bitrate = 1536, Container = "mkv", CodecVideo = "h264", CodecAudio = "aac",
                AudioTracks = [new() { Language = "eng", Default = true }] }],
        };

        private async Task<Case> BeginAsync(string name, bool hls, bool proxyNode, bool cut, bool preparedRoom = false, int? audiobookDuration = null, int partOffset = 0)
        {
            // Installing the manager directly bypasses PlayWithOwnerAsync's renewal after CloseAsync.
            if (Field(service, "_authorityLifetimeCts") is CancellationTokenSource { IsCancellationRequested: true } lifetime)
            {
                lifetime.Dispose();
                Set(service, "_authorityLifetimeCts", new CancellationTokenSource());
            }
            var media = proxyNode ? proxy : origin;
            wire.NextPlan = new(hls ? Hls : Direct, media);
            var manager = new PlaybackManager(provider.GetRequiredService<PlaybackApi>(), provider.GetRequiredService<CatalogApi>(), auth, api);
            var detail = WatchDetail(audiobookDuration);
            if (partOffset > 0) detail.Versions.Insert(0, new() { FileId = 41, Duration = partOffset, CodecAudio = "aac" });
            manager.UseWatchDetail(detail);
            manager.LeavesOnPausedTimeout = !audiobookDuration.HasValue;
            // PlayCoreAsync subscribes the same handlers; this fixture installs the manager directly.
            manager.SessionEnded += (Action<string, PlaybackSessionEndReason>)Delegate.CreateDelegate(typeof(Action<string, PlaybackSessionEndReason>),
                service, typeof(PlayerService).GetMethod("OnPlaybackSessionEnded", Flags)!);
            manager.ProgressReportingFailed += (Action<string>)Delegate.CreateDelegate(typeof(Action<string>), service,
                typeof(PlayerService).GetMethod("OnProgressReportingFailed", Flags)!);
            var starts = wire.Starts;
            // The WAV has one audio stream; the player verifies its selection on load. Non-default indices: unit tests.
            var session = await manager.StartSessionAsync(42, 0, forceStartPosition: true, audioTrackIndex: 0,
                disableProgressPersistence: audiobookDuration.HasValue,
                watchPartyPreparation: preparedRoom ? new("fixture-room", "transition") : null);
            var sessionId = manager.SessionId!;
            if (cut) media.Cut(sessionId, CutSeconds);
            Call(service, "EnsureMpvInitialized");
            var mpv = (MpvPlayer)Field(service, "_mpv")!;
            mpv.SetProperty("ao", "null");
            Set(service, "_playbackManager", manager);
            Property(service, "ContentId", "fixture-episode"); Property(service, "Versions", manager.WatchDetail!.Versions);
            if (audiobookDuration is int duration)
            {
                // This setup bypasses PlayCoreAsync, including its capture of the listener.
                Set(service, "_playbackProgressOwner", Activator.CreateInstance(
                    typeof(PlayerService).GetNestedType("PlaybackProgressOwner", BindingFlags.NonPublic)!,
                    manager, api.CaptureIdentityContext(), api.CaptureSettingsIdentityContext()));
                Property(service, "IsAudiobook", true);
                Set(service, "_audiobookPartOffsetSeconds", (double)partOffset);
                Set(service, "_audiobookTotalDurationSeconds", (double)partOffset + duration);
            }
            service.SetState(PlayerState.Expanded);
            object prepared;
            if (hls)
            {
                // The attempt's plan is HLS; its bytes are the progressive WAV this fixture can serve.
                var url = media.Url(sessionId);
                prepared = Activator.CreateInstance(typeof(PlayerService).GetNestedType("PreparedPlaybackTransport", BindingFlags.NonPublic)!,
                    Flags | BindingFlags.Public, null, [PlaybackTransportPlanner.Plan("direct", url), url, 0d, 0d, 0d, (double?)1200d, true], null)!;
            }
            else
            {
                var preparing = (Task)Call(service, "PreparePlaybackTransportAsync", session, manager.WatchDetail.Versions.Single(v => v.FileId == 42), manager.StreamUrl!, 0d, CancellationToken.None)!;
                await preparing;
                prepared = preparing.GetType().GetProperty("Result")!.GetValue(preparing)!;
            }
            Call(service, "ApplyPreparedTransport", prepared); Call(service, "BeginMpvLoad", prepared, preparedRoom);
            if (hls) Set(service, "_activeTransportPlan", PlaybackTransportPlanner.Plan(session));
            await Until(() => (bool)Field(service, "_transportHasFirstOutput")!, 10, name + ": the native media never produced output.");
            Check(wire.Starts == starts + 1, name + ": the fixture start was not the only start.");
            return new Case(name, manager, sessionId, media, mpv, wire.Starts);
        }

        private bool Replaced(Case run) => wire.Starts > run.Starts && run.Manager.SessionId is { } current && current != run.SessionId &&
            run.Manager.StreamUrl is { } next && run.Mpv.IsCurrentInput(next);

        private async Task PlayingAsync(Case run)
        {
            await Until(() => (bool)Field(service, "_transportHasFirstOutput")!, 15, run.Name + ": the replacement produced no output.");
            var from = run.Mpv.Position;
            await Until(() => run.Mpv.Position > from + 0.5, 10, run.Name + ": the replacement did not keep playing.");
            Check(!service.IsPaused && !run.Mpv.IsPaused, run.Name + ": the replacement did not keep the viewer playing.");
            Check(Field(service, "_playbackTerminalState") == null && service.State != PlayerState.Idle, run.Name + ": recovery ended in an error.");
        }

        private void AssertOneReplacement(Case run, double expected, double tolerance)
        {
            Check(wire.Starts == run.Starts + 1, $"{run.Name}: {wire.Starts - run.Starts} replacement starts, expected exactly one.");
            using var start = JsonDocument.Parse(wire.StartBodies.Last());
            var body = start.RootElement;
            Check(body.GetProperty("file_id").GetString() == "42", run.Name + ": the replacement started another file.");
            Check(body.TryGetProperty("audio_track_index", out var audio) && audio.GetInt32() == 0, run.Name + ": the replacement did not restate the audio track.");
            var position = body.GetProperty("start_position").GetDouble();
            Check(Math.Abs(position - expected) <= tolerance, $"{run.Name}: the replacement started at {position:F2}s, expected {expected:F2}s ±{tolerance:F1}.");
            Check(run.Media.Violations(run.SessionId) == 0, run.Name + ": the old URL was reopened after the server said the session was gone.");
            Check(Field(service, "_playbackTerminalState") == null, run.Name + ": recovery ended in an error.");
        }

        private double StartPosition()
        {
            using var start = JsonDocument.Parse(wire.StartBodies.Last());
            return start.RootElement.GetProperty("start_position").GetDouble();
        }

        /// <summary>
        /// Official #6608 on the real picker and Settings: choosing another profile ends the book or the video, its last
        /// position and its stop go out as the profile that was playing, and the same profile chosen again keeps playing.
        /// Dispatch SILO_NATIVE_TEST_ONLY=profile-switch-playback.
        /// </summary>
        internal async Task ProfileSwitchAsync(MainWindow window)
        {
            wire.Household = true;
            var navigation = provider.GetRequiredService<NavigationService>();
            var nav = (NavigationView)root.FindName("NavView");
            static IEnumerable<Button> Cards(ProfileSelectPage page) => Descendants(page).OfType<Button>()
                .Where(button => button.Tag is SiloPlayer.Core.Models.Auth.Profile && button.Visibility == Visibility.Visible);
            async Task<ProfileSelectPage> OpenPickerAsync()
            {
                Call(window, "SwitchProfile_Click", window, new RoutedEventArgs());
                await Until(() => navigation.Frame?.Content is ProfileSelectPage { IsLoaded: true } page && !page.ViewModel.IsLoading && Cards(page).Count() == 2,
                    10, "The profile picker did not show both profiles.");
                Check(!nav.IsPaneVisible, "The picker opened with the sidebar visible.");
                return (ProfileSelectPage)navigation.Frame!.Content;
            }
            static void Choose(ProfileSelectPage page, string id)
            {
                var card = Cards(page).Single(button => ((SiloPlayer.Core.Models.Auth.Profile)button.Tag).Id == id);
                ((Microsoft.UI.Xaml.Automation.Provider.IInvokeProvider)new Microsoft.UI.Xaml.Automation.Peers.ButtonAutomationPeer(card)
                    .GetPattern(Microsoft.UI.Xaml.Automation.Peers.PatternInterface.Invoke)).Invoke();
            }
            async Task HomeAsync(string id) => await Until(() => auth.SelectedProfileId == id && navigation.Frame?.Content is HomePage { IsLoaded: true } && nav.IsPaneVisible,
                15, $"Choosing {id} did not open its Home.");

            await BeginBookAsync();
            var book = service.Manager!; var session = book.SessionId!; var starts = wire.Starts;
            service.SetState(PlayerState.Minimized);
            Choose(await OpenPickerAsync(), "fixture");
            await HomeAsync("fixture");
            Check(ReferenceEquals(service.Manager, book) && book.SessionId == session && service.State == PlayerState.Minimized &&
                service.IsAudiobook && !service.IsPaused && wire.Starts == starts, "Choosing the same profile again disturbed the book.");
            var sent = wire.Writes.Count;
            Set(service, "_lastAudiobookProgressReportTicks", 0L);
            await Until(() => wire.Writes.Skip(sent).Contains(("book", "fixture")), 5, "The book stopped saving after its profile was chosen again.");
            await book.ReportProgressNowAsync(service.Position, false);
            Check(wire.Writes.Skip(sent).Contains(("progress", "fixture")), "The session stopped reporting after its profile was chosen again.");
            Program.Log("PASS: the same profile chosen again keeps the book playing and saving.");

            var owner = Field(service, "_playbackProgressOwner");
            Set(service, "_playbackProgressOwner", null);
            try
            {
                await (Task)Call(service, "ReportAudiobookProgressAsync", 193d, true)!;
                Check(!wire.BookPositions.Contains(193000), "An ownerless book borrowed the browsing identity.");
            }
            finally { Set(service, "_playbackProgressOwner", owner); }
            var listener = api.CaptureIdentityContext();
            auth.SelectProfile("fixture", profile: new() { Id = "fixture", Name = "Renamed", IsPrimary = true }, keepIdentity: true);
            await (Task)Call(service, "ReportSeekProgressAsync", 7d, false)!;
            Check(api.IsCurrentIdentityContext(listener) && wire.BookPositions.Contains(7000), "Editing the listener retired audiobook progress.");

            var picker = await OpenPickerAsync();
            var bounds = Cards(picker).Select(card => card.TransformToVisual(picker).TransformBounds(new(0, 0, card.ActualWidth, card.ActualHeight))).ToArray();
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var paneShown = false;
            var watch = nav.RegisterPropertyChangedCallback(NavigationView.IsPaneVisibleProperty,
                (_, _) => paneShown |= nav.IsPaneVisible && navigation.Frame?.Content is ProfileSelectPage);
            sent = wire.Writes.Count;
            wire.BeforeSync = ct => release.Task.WaitAsync(ct);
            try
            {
                Choose(picker, "second");
                await Until(() => wire.Writes.Skip(sent).Contains(("book", "fixture")) && wire.Writes.Skip(sent).Contains(("stop", "fixture")),
                    5, "The book's last position and stop did not go out as the profile that was listening.");
                Check(auth.SelectedProfileId == "fixture" && ReferenceEquals(navigation.Frame!.Content, picker) && !picker.ViewModel.CanUseProfileCards,
                    "The picker did not wait for the book's last position.");
                Check(bounds.SequenceEqual(Cards(picker).Select(card => card.TransformToVisual(picker).TransformBounds(new(0, 0, card.ActualWidth, card.ActualHeight)))),
                    "The cards moved while the book ended.");
                var saving = service.PendingProgressSave;
                Check(!nav.IsPaneVisible && service.State == PlayerState.Idle && service.Manager == null && !service.IsAudiobook,
                    "The old book remained visible during its save.");
                await MediaParityNativeFixture.CaptureAsync(picker, "profile-switch-ending.png");
                await HomeAsync("second"); // The response stays held past the drain deadline.
                Check(!paneShown, "The ended book brought the sidebar back over the picker.");
                Check(!saving.IsCompleted && service.State == PlayerState.Idle && service.Manager == null && !service.IsAudiobook &&
                    service.ContentId == null && service.Title == "" && Field(service, "_playbackCts") == null && !(bool)Field(service, "_closing")!,
                    "The book kept playing for the next profile.");
                await Task.Delay(800);
                Check(!wire.Writes.Any(write => write.Profile == "second"), "The next profile was given the book's position.");
                await service.PlayAsync("fixture-episode", fromStart: true).WaitAsync(TimeSpan.FromSeconds(10));
                Check(!saving.IsCompleted, "The new profile's first start waited for the previous listener's save.");
            }
            finally
            {
                wire.BeforeSync = null; release.TrySetResult();
                nav.UnregisterPropertyChangedCallback(NavigationView.IsPaneVisibleProperty, watch);
            }
            Program.Log("PASS: choosing another profile ends the book, saved and stopped by the profile that was listening.");

            await Until(() => service.ContentId == "fixture-episode" && !service.IsLoading && (bool)Field(service, "_transportHasFirstOutput")!, 10, "The video did not start.");
            service.SetState(PlayerState.Minimized);
            sent = wire.Writes.Count;
            var stops = wire.Stops;
            navigation.Navigate<SettingsPage>("Profiles");
            await Until(() => navigation.Frame?.Content is SettingsPage { IsLoaded: true }, 10, "Settings did not open.");
            var target = new SiloPlayer.Core.Models.Auth.Profile { Id = "fixture", Name = "Fixture", IsPrimary = true };
            var progress = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var stop = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            wire.BeforeProgress = ct => progress.Task.WaitAsync(ct);
            wire.BeforeStop = ct => stop.Task.WaitAsync(ct);
            var report = service.Manager!.ReportProgressNowAsync(12, false);
            try
            {
                var choosing = (Task)Call(navigation.Frame!.Content, "UseProfileAsync", target)!;
                await Until(() => wire.HeldStop != null && wire.Writes.Skip(sent).Contains(("stop", "second")), 4, "Held progress prevented DELETE.");
                using var deletion = JsonDocument.Parse(wire.HeldStop!);
                Check(deletion.RootElement.GetProperty("sequence").GetInt64() > 1 && deletion.RootElement.GetProperty("is_paused").GetBoolean() &&
                    deletion.RootElement.GetProperty("position").GetDouble() >= 0, "DELETE did not carry a newer, final sample.");
                Check(!report.IsCompleted && !choosing.IsCompleted && auth.SelectedProfileId == "second", "Stop lost its outgoing identity.");
                starts = wire.Starts;
                // This is the ordinary PlayAsync entry used by the household stream link.
                await service.PlayAsync("fixture-episode", fileId: 42);
                Check(wire.Starts == starts && service.State == PlayerState.Idle, "A stream started while the old profile drained.");
                stop.SetResult();
                await choosing;
            }
            finally
            {
                wire.BeforeProgress = wire.BeforeStop = null;
                progress.TrySetResult(); stop.TrySetResult();
                try { await report; } catch (OperationCanceledException) { /* The old identity is retired. */ }
            }
            await HomeAsync("fixture");
            Check(service.State == PlayerState.Idle && service.Manager == null && wire.Stops == stops + 1 &&
                wire.Writes.Skip(sent).Contains(("stop", "second")) && wire.Writes.Skip(sent).All(write => write.Profile == "second"),
                "Switching in Settings did not end the minimized video as the profile that was watching.");
            Program.Log("PASS: switching in Settings ends a minimized video, stopped by the profile that was watching.");

            sent = wire.Writes.Count;
            foreach (var cancel in new[] { true, false })
            {
                using var cts = new CancellationTokenSource();
                var held = wire.HoldNextStart();
                var preparation = service.PlayAsync("fixture-book", startPositionOverride: 310, cancellationToken: cts.Token);
                try
                {
                    await wire.StartHeld.Task.WaitAsync(TimeSpan.FromSeconds(5));
                    Check(service.IsAudiobook && (double)Field(service, "_audiobookPartOffsetSeconds")! == 300, "The book never reached part two.");
                    if (cancel) { cts.Cancel(); held.TrySetResult(); }
                    else held.SetException(new InvalidOperationException("Synthetic start failure"));
                    await preparation.WaitAsync(TimeSpan.FromSeconds(10));
                }
                finally { held.TrySetResult(); }
                Check(service.State == PlayerState.Idle && service.Manager == null && !service.IsAudiobook && service.ContentId == null &&
                    service.Versions.Count == 0 && Field(service, "_playbackProgressOwner") == null &&
                    (double)Field(service, "_audiobookTotalDurationSeconds")! == 0, "Abandoned preparation retained a book.");
            }
            Check(service.ErrorMessage != null, "The startup failure was not reported.");
            Call(window, "ErrorDismiss_Click", window, new RoutedEventArgs());
            Choose(await OpenPickerAsync(), "second");
            await HomeAsync("second");
            await service.CloseAsync(); // Logout closes even an idle player.
            Check(!wire.Writes.Skip(sent).Any(write => write.Kind == "book"), "Idle close saved an abandoned book.");

            await service.PlayAsync("fixture-episode", fromStart: true);
            await Until(() => !service.IsLoading && service.Manager != null && (bool)Field(service, "_transportHasFirstOutput")!, 10, "The video did not load.");
            // Both a video and a book can have a seek outstanding when the next book takes over.
            foreach (var position in new[] { 173d, 174d })
            {
                var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                wire.BeforeProgress = ct => hold.Task.WaitAsync(ct);
                var seek = (Task)Call(service, "ReportSeekProgressAsync", position, false)!;
                try
                {
                    await BeginBookAsync();
                    Check(!seek.IsCompleted, "The seek did not overlap the replacement.");
                }
                finally { wire.BeforeProgress = null; hold.TrySetResult(); }
                await seek;
                Check(!wire.BookPositions.Contains((long)(position * 1000)), "A delayed seek overwrote the replacement book.");
            }

            service.SetState(PlayerState.Minimized);
            picker = await OpenPickerAsync();
            var gate = (SemaphoreSlim)Field(service, "_transportRestartGate")!;
            await gate.WaitAsync();
            try
            {
                Choose(picker, "fixture");
                await Until(() => (bool)Field(service, "_closing")!, 3, "The picker did not begin local close.");
                await Until(() => picker.ViewModel.CanUseProfileCards, 8, "The failed choice could not be retried.");
                Check(auth.SelectedProfileId == "second" && ReferenceEquals(navigation.Frame!.Content, picker) &&
                    picker.ViewModel.ErrorMessage != null && service.State == PlayerState.Minimized,
                    "The picker transferred a player still waiting for the transport gate.");
            }
            finally { gate.Release(); }
            await service.CloseAsync();
            Choose(picker, "second");
            await HomeAsync("second");

            await BeginBookAsync();
            service.SetState(PlayerState.Minimized);
            navigation.Navigate<SettingsPage>("Profiles");
            await Until(() => navigation.Frame?.Content is SettingsPage { IsLoaded: true }, 10, "Settings did not reopen.");
            var final = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            wire.BeforeSync = ct => final.Task.WaitAsync(ct);
            try
            {
                var choice = (Task)Call(navigation.Frame!.Content, "UseProfileAsync", target)!;
                await Until(() => service.State == PlayerState.Idle && !service.PendingProgressSave.IsCompleted, 4, "Final save was not held.");
                navigation.Navigate(typeof(Page));
                var destination = navigation.Frame.Content;
                var close = service.CloseAsync();
                Check(!close.IsCompleted, "Logout would retire authentication before saving the book.");
                final.SetResult();
                await Task.WhenAll(choice, close);
                Check(auth.SelectedProfileId == "second" && ReferenceEquals(destination, navigation.Frame.Content),
                    "A departed Settings page selected a profile or redirected Home.");
            }
            finally { wire.BeforeSync = null; final.TrySetResult(); }

            await BeginBookAsync();
            service.SetPaused(true);
            await Until(() => service.IsPaused, 3, "The book did not pause before the reanchor.");
            var pausedBook = service.Manager!;
            var originalPlan = pausedBook.CurrentSession!;
            var reporting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var answer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            wire.BeforeProgress = ct => { reporting.TrySetResult(); return answer.Task.WaitAsync(ct); };
            var reanchoring = (Task)Call(service, "ReportSeekProgressAsync", 137d, true)!;
            try
            {
                await reporting.Task.WaitAsync(TimeSpan.FromSeconds(3));
                var newPlan = await pausedBook.ReplanSeekAsync(137);
                Check(!reanchoring.IsCompleted && newPlan.SessionId == originalPlan.SessionId && !ReferenceEquals(originalPlan, newPlan),
                    "The seek report did not overlap a same-session reanchor.");
            }
            finally { wire.BeforeProgress = null; answer.TrySetResult(); }
            await reanchoring;
            Check(wire.BookPositions.Contains(137000), "The reanchor lost the paused book's forced seek save.");

            var earlier = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var last = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            wire.BeforeSync = ct => earlier.Task.WaitAsync(ct);
            try
            {
                var seeking = (Task)Call(service, "ReportSeekProgressAsync", 138d, true)!;
                await Until(() => wire.BookPositions.Contains(138000), 3, "The seek's catalog overwrite did not dispatch.");
                var writes = wire.BookPositions.Count;
                // A burst of forced slider samples must leave just one position for close to replace.
                var samples = Enumerable.Range(140, 100).Select(position =>
                    (Task)Call(service, "ReportAudiobookProgressAsync", (double)position, true)!).ToArray();
                wire.BeforeSync = ct => last.Task.WaitAsync(ct);
                var closing = service.CloseAsync();
                await Until(() => service.State == PlayerState.Idle && !service.PendingProgressSave.IsCompleted, 4, "Close did not detach the book.");
                Check(ReferenceEquals(closing, service.CloseAsync()), "Concurrent close did not share the final book barrier.");
                starts = wire.Starts;
                wire.NextPlan = new(Direct, origin, FileId: 41);
                var replay = service.PlayAsync("fixture-book", fromStart: true);
                await Until(() => Field(service, "_playRequestCts") != null || replay.IsCompleted, 3, "Replay never reached preparation.");
                Check(!seeking.IsCompleted && !closing.IsCompleted && !replay.IsCompleted && wire.Starts == starts && wire.BookPositions.Count == writes,
                    "Close or replay overtook an already-dispatched seek overwrite.");
                earlier.SetResult();
                await seeking;
                await Until(() => wire.BookPositions.Count == writes + 1, 3, "The queued final overwrite did not dispatch.");
                Check(!closing.IsCompleted && !replay.IsCompleted && wire.Starts == starts, "Replay overtook a pending final overwrite.");
                last.SetResult();
                await Task.WhenAll(closing, replay, Task.WhenAll(samples)).WaitAsync(TimeSpan.FromSeconds(10));
                Check(wire.Starts == starts + 1, "The saved book did not reopen.");
                Check(!wire.BookPositions.Skip(writes).Any(position => position is >= 140000 and < 240000),
                    "Obsolete slider samples were dispatched ahead of the final overwrite.");
            }
            finally { wire.BeforeSync = null; earlier.TrySetResult(); last.TrySetResult(); }
            await CheckBookSeekOrderingAsync();
            await CheckFailedBookCloseAsync();

            wire.NextPlan = new(Direct, origin, SourceStart: 1);
            await service.PlayAsync("fixture-book", startPositionOverride: 301);
            await Until(() => service.ActiveMediaFileId == 42 && (bool)Field(service, "_transportHasFirstOutput")!, 10, "Part two did not play.");
            var retiring = service.Manager!;
            stops = wire.Stops;
            wire.StartFailures.Enqueue(new PlaybackPlanTerminalException("stream_limit_reached", null, retryable: true));
            wire.StartFailures.Enqueue(new InvalidOperationException("Synthetic replacement failure"));
            await (Task)Call(service, "RecoverInterruptedStreamAsync", 900d, "progress-reporting-failed", null)!;
            Check(wire.StartFailures.IsEmpty && wire.Stops == stops + 1 && retiring.CurrentSession == null &&
                ReferenceEquals(service.Manager, retiring) && Field(service, "_playbackTerminalState") != null,
                "The failed retry did not retain the book after retiring its transport.");
            sent = wire.Writes.Count;
            Choose(await OpenPickerAsync(), "fixture");
            await HomeAsync("fixture");
            Check(wire.Writes.Skip(sent).Contains(("book", "second")) && wire.BookPositions.Last() == 900000,
                "Switching after a failed replacement lost the outgoing listener's whole-book position.");

            await BeginBookAsync();
            service.SetState(PlayerState.Minimized);
            await service.PendingProgressSave.WaitAsync(TimeSpan.FromSeconds(3));
            var overwrite = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var acknowledgement = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            wire.BeforeSync = ct => overwrite.Task.WaitAsync(ct);
            sent = wire.Writes.Count;
            try
            {
                var saving = (Task)Call(service, "ReportAudiobookProgressAsync", 201d, true)!;
                await Until(() => wire.BookPositions.Last() == 201000, 3, "The earlier overwrite did not dispatch.");
                await gate.WaitAsync();
                try
                {
                    Call(window, "Logout_Click", window, new RoutedEventArgs());
                    await Until(() => (bool)Field(service, "_closing")!, 3, "Sign-out did not start local shutdown.");
                    await Task.Delay(5500);
                    Check(auth.SelectedProfileId == "fixture" && service.State == PlayerState.Minimized,
                        "Sign-out retired a listener while local shutdown was blocked.");
                }
                finally { gate.Release(); }
                await Until(() => service.State == PlayerState.Idle, 4, "Sign-out did not detach playback.");
                await Task.Delay(5500);
                Check(auth.SelectedProfileId == "fixture" && !saving.IsCompleted,
                    "Sign-out retired a listener with the final overwrite still queued.");
                wire.BeforeSync = ct => acknowledgement.Task.WaitAsync(ct);
                overwrite.SetResult();
                await Until(() => wire.Writes.Skip(sent).Count(write => write == ("book", "fixture")) == 2, 3, "Final overwrite did not dispatch.");
                await Task.Delay(500);
                Check(auth.SelectedProfileId == "fixture", "Sign-out treated dispatch as acknowledgement.");
                acknowledgement.SetResult();
                await Until(() => auth.SelectedProfileId == null, 8, "Sign-out did not finish after the overwrite was released.");
                Check(wire.Writes.Skip(sent).Count(write => write == ("book", "fixture")) == 2 && wire.BookPositions.Last() != 201000,
                    "Sign-out lost the final whole-book position.");
            }
            finally { wire.BeforeSync = null; overwrite.TrySetResult(); acknowledgement.TrySetResult(); }
        }

        private async Task CheckFailedBookCloseAsync()
        {
            var listener = api.CaptureIdentityContext();
            async Task FailCloseAsync()
            {
                await service.PendingProgressSave;
                wire.BeforeSync = _ => Task.FromException(new HttpRequestException("Offline"));
                try { await service.CloseAsync(); }
                finally { wire.BeforeSync = null; }
            }
            await FailCloseAsync();
            var failed = wire.BookPositions.Last();
            var sent = wire.BookPositions.Count;
            Call(service, "RetryFailedBookSaves", listener);
            await service.PendingProgressSave;
            Check(wire.BookPositions.Skip(sent).SequenceEqual(new[] { failed }), "Retry lost the detached listener's last position.");
            await (Task)Call(service, "DrainOutgoingPlaybackAsync", true)!;

            await BeginBookAsync();
            await FailCloseAsync();
            await BeginBookAsync();
            await (Task)Call(service, "ReportAudiobookProgressAsync", 13d, true)!;
            sent = wire.BookPositions.Count;
            Call(service, "RetryFailedBookSaves", listener);
            await service.PendingProgressSave;
            Check(wire.BookPositions.Count == sent, "Retry overwrote a newer listening position.");
            await service.CloseAsync();
        }

        private async Task CheckBookSeekOrderingAsync()
        {
            await Until(() => service.ActiveMediaFileId == 41 && !service.IsSwitchingContent && (bool)Field(service, "_transportHasFirstOutput")!,
                10, "Part one did not reopen.");
            service.SetPaused(true);
            await Until(() => service.IsPaused, 3, "Part one did not pause.");
            var starts = wire.Starts;
            foreach (var target in new[] { 8d, 301d })
            {
                var sync = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                wire.BeforeSync = ct => sync.Task.WaitAsync(ct);
                try
                {
                    Set(service, "_lastAudiobookProgressReportTicks", 0L);
                    var periodic = (Task)Call(service, "ReportAudiobookProgressAsync", 4d, false)!;
                    Check(!periodic.IsCompleted, "The periodic catalog save was not held.");
                    service.SeekTo(350);
                    await Until(() => Field(service, "_playRequestCts") != null, 3, "The cross-part seek did not reach the save barrier.");
                    if (target > 300) wire.NextPlan = new(Direct, origin, SourceStart: 1);
                    service.SeekTo(target);
                    sync.SetResult();
                    await periodic;
                    await Until(() => Field(service, "_viewerPlayReservation") == null, 10, "The part change never settled.");
                    if (target < 300) Check(service.ActiveMediaFileId == 41 && wire.Starts == starts, "A stale part change overrode the local seek.");
                    else Check(wire.Starts == starts + 1 && StartPosition() == 1, "The first cross-part target won over the newer target.");
                }
                finally { wire.BeforeSync = null; sync.TrySetResult(); }
            }

            await Until(() => service.ActiveMediaFileId == 42 && !service.IsSwitchingContent && (bool)Field(service, "_transportHasFirstOutput")!,
                10, "The latest part change did not play.");
            service.SetPaused(true);
            await Until(() => service.IsPaused, 3, "Part two did not pause.");
            // Hold the final EOF between its claim and publication, then commit a newer local seek.
            var end = Call(service, "TryClaimMpvEndSignal", "eof-reached", null);
            Check(end != null, "The final EOF could not be claimed.");
            var boundary = (long)Field(service, "_audiobookSeekRevision")! + 1;
            Set(service, "_audiobookSeekRevision", boundary);
            var beforeSeek = wire.BookPositions.Count;
            service.SeekTo(304);
            await Until(() => wire.BookPositions.Skip(beforeSeek).Contains(304000), 3, "The local seek did not commit.");
            Call(service, "CompleteAudiobook", end, boundary, 1499d, 1500d);
            await service.PendingProgressSave;
            Check(Field(service, "_completedAudiobook") == null && !wire.BookPositions.Skip(beforeSeek).Contains(1500000),
                "A stale final EOF overwrote the local seek.");
            var reply = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var posted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            wire.BeforeProgress = ct => { posted.TrySetResult(); return reply.Task.WaitAsync(ct); };
            var seek = (Task)Call(service, "ReportSeekProgressAsync", 1498d, true)!;
            try
            {
                await posted.Task.WaitAsync(TimeSpan.FromSeconds(3));
                await service.Manager!.ReplanSeekAsync(1198);
                Call(service, "HandleMpvEndSignal", "eof-reached");
                await Until(() => wire.BookPositions.Last() == 1500000, 3, "EOF did not save the whole book's end.");
                Check(!seek.IsCompleted, "The reanchor report was not held across EOF.");
            }
            finally { wire.BeforeProgress = null; reply.TrySetResult(); }
            await seek;
            Check(wire.BookPositions.Last() == 1500000, "A delayed reanchor overwrote the completed book.");

            // Leave the completed book and start a playing final part, without a retained EOF.
            await service.CloseAsync();
            wire.NextPlan = new(Direct, origin, SourceStart: 1);
            await service.PlayAsync("fixture-book", startPositionOverride: 301);
            await Until(() => service.ActiveMediaFileId == 42 && !service.IsPaused && !service.IsSwitchingContent &&
                (bool)Field(service, "_transportHasFirstOutput")!, 10, "Part two did not restart.");
            await service.PendingProgressSave.WaitAsync(TimeSpan.FromSeconds(3));
            var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            wire.BeforeSync = ct => held.Task.WaitAsync(ct);
            try
            {
                Set(service, "_lastAudiobookProgressReportTicks", 0L);
                var periodic = (Task)Call(service, "ReportAudiobookProgressAsync", 1498d, false)!;
                Check(!periodic.IsCompleted, "The final part's periodic save was not held.");
                var writes = wire.BookPositions.Count;
                wire.NextPlan = new(Direct, origin, SourceStart: 8, FileId: 41);
                service.SeekTo(8);
                await Until(() => Field(service, "_playRequestCts") != null, 3, "The backward seek did not reach the save barrier.");
                Call(service, "HandleMpvEndSignal", "eof-reached");
                held.SetResult();
                await periodic;
                await Until(() => service.ActiveMediaFileId == 41 && !service.IsSwitchingContent &&
                    (bool)Field(service, "_transportHasFirstOutput")!, 10, "Outgoing EOF displaced the backward seek.");
                Check(StartPosition() == 8 && !wire.BookPositions.Skip(writes).Contains(1500000),
                    "The outgoing file completed the book instead of honoring the listener's position.");
            }
            finally { wire.BeforeSync = null; held.TrySetResult(); }

            var sleepHold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            wire.BeforeSync = ct => sleepHold.Task.WaitAsync(ct);
            try
            {
                var saving = (Task)Call(service, "ReportAudiobookProgressAsync", 9d, true)!;
                starts = wire.Starts;
                service.SeekTo(350);
                await Until(() => Field(service, "_playRequestCts") != null, 3, "The seek did not wait for the held save.");
                Call(service, "HandleMpvEndSignal", "eof-reached");
                Check(Field(service, "_suppressedEpisodeEnd") != null, "The part boundary was not deferred.");
                service.SetAudiobookSleepTimer(TimeSpan.FromMilliseconds(100), null);
                await Until(() => service.AudiobookSleepDeadline == null && service.Mpv!.IsPaused, 5, "Sleep did not stop the outgoing part.");
                Check(Field(service, "_suppressedEpisodeEnd") == null, "Sleep left a deferred EOF available for replay.");
                sleepHold.SetResult();
                await saving;
                await Until(() => Field(service, "_viewerPlayReservation") == null, 5, "Sleep did not retire the seek.");
                Check(service.ActiveMediaFileId == 41 && service.Mpv!.IsPaused && wire.Starts == starts,
                    "A deferred part boundary restarted playback after sleep.");
            }
            finally { wire.BeforeSync = null; sleepHold.TrySetResult(); }
        }

        private async Task EndAsync(Case run)
        {
            if (service.State != PlayerState.Idle) await service.CloseAsync();
            run.Manager.Dispose();
            await Task.Delay(200);
        }
    }

    private static IEnumerable<DependencyObject> Descendants(DependencyObject root)
    {
        yield return root;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            foreach (var child in Descendants(VisualTreeHelper.GetChild(root, i))) yield return child;
    }
    private static object? Call(object target, string name, params object?[] args) => target.GetType().GetMethod(name, Flags)!.Invoke(target, args);
    private static object? Field(object target, string name) => target.GetType().GetField(name, Flags)!.GetValue(target);
    private static void Set(object target, string name, object? value) => target.GetType().GetField(name, Flags)!.SetValue(target, value);
    private static void Property(object target, string name, object value) => target.GetType().GetProperty(name)!.SetValue(target, value);
    private static void Check(bool value, string message) { if (!value) throw new InvalidOperationException(message); }
    private static async Task Until(Func<bool> predicate, int seconds, string message) { var watch = Stopwatch.StartNew(); while (!predicate() && watch.Elapsed.TotalSeconds < seconds) await Task.Delay(50); Check(predicate(), message); }

    /// <summary>
    /// Twenty seconds of silent PCM per session over byte ranges. A cut session's responses stop after six seconds and are
    /// dropped once the session is refused, like a stream the server stops serving; its reconnects get the refusal.
    /// A request from byte zero after the refusal is a reopen of that attempt's URL (one reopen can make several, one per
    /// mpv probe call once its reader fails).
    /// </summary>
    internal sealed class MediaServer : IDisposable
    {
        internal enum Refusal { None = 0, NotFound = 404, Gone = 410, Unavailable = 503 }
        private sealed class Entry
        {
            internal volatile Refusal Refusal;
            internal long Cut = -1;
            internal int LoadsAfterRefusal, Violations;
            internal volatile bool Blocked;
            internal Action? OnReopen;
            internal Task? ResponseHold;
            internal readonly TaskCompletionSource Refused = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        private readonly HttpListener _listener = new();
        private readonly byte[] _wave = Wave();
        private readonly ConcurrentDictionary<string, Entry> _entries = new();
        internal string Origin { get; }
        internal MediaServer()
        {
            var port = new TcpListener(IPAddress.Loopback, 0); port.Start(); var number = ((IPEndPoint)port.LocalEndpoint).Port; port.Stop();
            Origin = "http://127.0.0.1:" + number; _listener.Prefixes.Add(Origin + "/"); _listener.Start(); _ = Serve();
        }
        internal string Url(string session) => Origin + "/stream/direct/" + session;
        internal void HoldResponse(string session, Task hold) => Get(session).ResponseHold = hold;
        internal void Cut(string session, double seconds) => Get(session).Cut = 44 + (long)(seconds * 192000);
        internal void Refuse(string session, Refusal refusal) { var entry = Get(session); entry.Refusal = refusal; entry.Refused.TrySetResult(); }
        /// <summary>The server answered a session request 404 or 410 for this attempt: any later load of its URL is a violation.</summary>
        internal void Block(string session) => Get(session).Blocked = true;
        internal void OnReopen(string session, Action action) => Get(session).OnReopen = action;
        internal bool ReopenSeen(string session) => Volatile.Read(ref Get(session).OnReopen) == null && LoadsAfterRefusal(session) > 0;
        internal int LoadsAfterRefusal(string session) => Volatile.Read(ref Get(session).LoadsAfterRefusal);
        internal int Violations(string session) => Volatile.Read(ref Get(session).Violations);
        private Entry Get(string session) => _entries.GetOrAdd(session, _ => new());

        private async Task Serve()
        {
            try
            {
                while (_listener.IsListening)
                {
                    var context = await _listener.GetContextAsync();
                    _ = Task.Run(() => HandleAsync(context));
                }
            }
            catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException or IOException) { }
        }

        private async Task HandleAsync(HttpListenerContext context)
        {
            try
            {
                var path = context.Request.Url!.AbsolutePath;
                if (!path.StartsWith("/stream/direct/", StringComparison.Ordinal)) { context.Response.StatusCode = 404; context.Response.Close(); return; }
                var entry = Get(path["/stream/direct/".Length..]);
                if (entry.ResponseHold is { } hold) await hold;
                var range = (context.Request.Headers["Range"] ?? "bytes=0-").Split('=')[1].Split('-');
                var start = long.Parse(range[0]);
                long? to = range.Length > 1 && range[1].Length > 0 ? long.Parse(range[1]) : null;
                if (start == 0 && entry.Refusal != Refusal.None)
                {
                    Interlocked.Increment(ref entry.LoadsAfterRefusal);
                    if (entry.Blocked) Interlocked.Increment(ref entry.Violations);
                    Interlocked.Exchange(ref entry.OnReopen, null)?.Invoke();
                }
                if (entry.Refusal is var refusal and not Refusal.None)
                {
                    // An origin answers the attempt's 404; a proxy node answers every refusal with a generic 410.
                    var text = refusal switch
                    {
                        Refusal.NotFound => "{\"error\":\"playback_session_not_found\",\"message\":\"Playback session not found\"}",
                        Refusal.Gone => "Gone",
                        _ => "{\"error\":\"unavailable\",\"message\":\"Playback is temporarily unavailable.\"}",
                    };
                    var bytes = Encoding.UTF8.GetBytes(text);
                    context.Response.StatusCode = (int)refusal;
                    context.Response.ContentType = refusal == Refusal.Gone ? "text/plain" : "application/json";
                    context.Response.Headers["Cache-Control"] = "no-store";
                    context.Response.ContentLength64 = bytes.Length;
                    await context.Response.OutputStream.WriteAsync(bytes);
                    context.Response.Close();
                    return;
                }
                if (start >= _wave.Length) { context.Response.StatusCode = 416; context.Response.Close(); return; }
                var end = Math.Min(to ?? _wave.Length - 1, _wave.Length - 1);
                context.Response.StatusCode = 206; context.Response.ContentLength64 = end - start + 1;
                context.Response.Headers["Content-Range"] = $"bytes {start}-{end}/{_wave.Length}";
                if (entry.Cut > start)
                {
                    await context.Response.OutputStream.WriteAsync(_wave.AsMemory((int)start, (int)(Math.Min(entry.Cut, end + 1) - start)));
                    await context.Response.OutputStream.FlushAsync();
                    try { await entry.Refused.Task.WaitAsync(TimeSpan.FromSeconds(60)); } catch (TimeoutException) { }
                    context.Response.Abort();
                    return;
                }
                await context.Response.OutputStream.WriteAsync(_wave.AsMemory((int)start, (int)(end - start + 1)));
                context.Response.Close();
            }
            catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException or IOException or InvalidOperationException) { }
        }

        private static byte[] Wave()
        {
            const int rate = 48000, size = rate * 4 * 20;
            using var stream = new MemoryStream(); using var writer = new BinaryWriter(stream);
            writer.Write(Encoding.ASCII.GetBytes("RIFF")); writer.Write(size + 36); writer.Write(Encoding.ASCII.GetBytes("WAVEfmt "));
            writer.Write(16); writer.Write((short)1); writer.Write((short)2); writer.Write(rate); writer.Write(rate * 4); writer.Write((short)4); writer.Write((short)16);
            writer.Write(Encoding.ASCII.GetBytes("data")); writer.Write(size); writer.Write(new byte[size]); return stream.ToArray();
        }
        public void Dispose() => _listener.Close();
    }

    /// <summary>
    /// The synthetic API: protocol-v3 starts open fixture-session-N; progress and replan answer per session (live, 404 for
    /// an expired attempt, 503, or a typed final 410), and a 404 or 410 marks that attempt's media URL as dead.
    /// </summary>
    private sealed class Wire(MediaServer origin, MediaServer proxy) : HttpMessageHandler
    {
        internal sealed record Plan(string Delivery, MediaServer Media, bool BurnIn = false, double SourceStart = 0, int FileId = 42);
        internal int ShuffleCreates;
        internal Plan? NextPlan;
        private readonly ConcurrentDictionary<string, Plan> _plans = new();
        internal readonly ConcurrentDictionary<string, string> EndReasons = new();
        private readonly ConcurrentDictionary<string, string> _control = new();
        private readonly ConcurrentDictionary<string, ConcurrentQueue<string>> _replanAnswers = new();
        private readonly ConcurrentDictionary<string, ConcurrentQueue<int>> _progress = new();
        private readonly ConcurrentDictionary<string, ConcurrentQueue<int>> _replans = new();
        private readonly ConcurrentDictionary<string, TaskCompletionSource> _replanHolds = new();
        private TaskCompletionSource? _startHold;
        private int _starts, _stops, _plansIssued;
        internal int Starts => Volatile.Read(ref _starts);
        internal int Stops => Volatile.Read(ref _stops);
        internal ConcurrentQueue<string> StartBodies { get; } = new();
        internal ConcurrentQueue<Exception> StartFailures { get; } = new();
        internal ConcurrentQueue<long> BookPositions { get; } = new();
        internal ConcurrentQueue<string> SyncBodies { get; } = new();
        internal bool Household;
        /// <summary>Every playback write with the profile it was sent as.</summary>
        internal ConcurrentQueue<(string Kind, string Profile)> Writes { get; } = new();
        internal Func<CancellationToken, Task>? BeforeSync;
        internal Func<CancellationToken, Task>? BeforeProgress, BeforeStop;
        internal volatile string? HeldStop;
        internal TaskCompletionSource StartHeld { get; private set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource ReplanHeld { get; private set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal void Expire(string session) => _control[session] = "missing";
        internal void Unavailable(string session) => _control[session] = "unavailable";
        internal void End(string session, string code) => _control[session] = code;
        internal void RemoveBurnIn(string session) => _plans[session] = _plans[session] with { BurnIn = false };
        internal void QueueReplan(string session, string answer) => _replanAnswers.GetOrAdd(session, _ => new()).Enqueue(answer);
        internal TaskCompletionSource HoldNextStart()
        {
            StartHeld = new(TaskCreationOptions.RunContinuationsAsynchronously);
            return _startHold = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        internal TaskCompletionSource HoldReplan(string session)
        {
            ReplanHeld = new(TaskCreationOptions.RunContinuationsAsynchronously);
            return _replanHolds[session] = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        internal int[] ProgressStatuses(string session) => _progress.TryGetValue(session, out var statuses) ? statuses.ToArray() : [];
        internal int[] ReplanStatuses(string session) => _replans.TryGetValue(session, out var statuses) ? statuses.ToArray() : [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Check(request.RequestUri!.Host == Host, "Unexpected fixture origin.");
            var path = request.RequestUri.AbsolutePath;
            var kind = request.Method == HttpMethod.Delete ? "stop" : request.Method != HttpMethod.Post ? null :
                path.EndsWith("/sync/progress") ? "book" : path.EndsWith("/progress") ? "progress" : null;
            if (kind != null) Writes.Enqueue((kind, request.Headers.TryGetValues("X-Profile-Id", out var profile) ? profile.Single() : ""));
            if (Household && path == "/api/v2/profiles")
                return Json(new { items = new[] { new { id = "fixture", name = "Fixture", is_primary = true, has_pin = false }, new { id = "second", name = "Second", is_primary = false, has_pin = false } } });
            if (Household && path == "/api/v2/auth/me") return Json(new { id = "fixture", username = "Fixture", role = "user" });
            if (request.Method == HttpMethod.Get && path == "/api/v2/watch/fixture-book")
                return Json(new { content_id = "fixture-book", type = "audiobook", versions = new[] {
                    new { file_id = 41, duration = 300, codec_audio = "aac" }, new { file_id = 42, duration = 1200, codec_audio = "aac" } } });
            if (request.Method == HttpMethod.Get && path.StartsWith("/api/v2/watch/fixture-"))
                return Json(new { content_id = path.Split('/').Last(), type = "episode", series_id = "series",
                    versions = new[] { 42, 43 }.Select(file => new { file_id = file, duration = 1200, bitrate = 1536,
                        container = "mkv", codec_video = "h264", codec_audio = "aac", audio_tracks = new[] { new { language = "eng", @default = true } } }) });
            if (request.Method == HttpMethod.Post && path == "/api/v2/shuffles")
                Interlocked.Increment(ref ShuffleCreates);
            if (path.EndsWith("/capabilities") && path.Contains("/playback/"))
                return Json(new { allowed = true, state = "available", installation_id = "fixture-install", protocol_versions = new[] { 3 }, features = new[] { "fixed_media_file_v1", "paused_timeout_v1" } });
            var parts = path.Split('/');
            var id = parts.Length > 4 ? parts[4] : "";
            if (request.Method == HttpMethod.Post && path.EndsWith("/start"))
            {
                if (StartFailures.TryDequeue(out var failure)) throw failure;
                if (Interlocked.Exchange(ref _startHold, null) is { } hold) { StartHeld.TrySetResult(); await hold.Task.WaitAsync(ct); }
                var text = await request.Content!.ReadAsStringAsync(ct);
                using var body = JsonDocument.Parse(text);
                StartBodies.Enqueue(text);
                var session = "fixture-session-" + Interlocked.Increment(ref _starts);
                var plan = _plans[session] = Interlocked.Exchange(ref NextPlan, null) ?? new(Direct, origin);
                var audio = body.RootElement.TryGetProperty("audio_track_index", out var index) ? index.GetInt32() : 0;
                return Json(Decision(session, plan, audio));
            }
            if (request.Method == HttpMethod.Post && path.EndsWith("/sync/progress"))
            {
                var text = await request.Content!.ReadAsStringAsync(ct);
                SyncBodies.Enqueue(text);
                using var body = JsonDocument.Parse(text);
                var item = body.RootElement.GetProperty("items")[0];
                if (item.TryGetProperty("position_ms", out var position)) BookPositions.Enqueue(position.GetInt64());
                if (BeforeSync is { } beforeSync) await beforeSync(ct);
                var mediaItemId = item.TryGetProperty("media_item_id", out var bookId) ? bookId.GetString() : "fixture-book";
                return Json(new
                {
                    items = new[] { new { index = 0, media_item_id = mediaItemId, status = "success" } },
                    summary = new { total = 1, succeeded = 1, failed = 0 },
                });
            }
            if (request.Method == HttpMethod.Post && path.EndsWith("/progress"))
            {
                if (BeforeProgress is { } beforeProgress) await beforeProgress(ct);
                var (status, response) = Answer(id, _control.GetValueOrDefault(id));
                _progress.GetOrAdd(id, _ => new()).Enqueue(status);
                return response ?? Json(new { outcome = "applied" });
            }
            if (request.Method == HttpMethod.Post && path.EndsWith("/replan"))
            {
                var text = await request.Content!.ReadAsStringAsync(ct);
                if (_replanHolds.TryRemove(id, out var hold)) { ReplanHeld.TrySetResult(); await hold.Task.WaitAsync(ct); }
                var queued = _replanAnswers.TryGetValue(id, out var answers) && answers.TryDequeue(out var next) ? next : null;
                var (status, response) = Answer(id, queued ?? _control.GetValueOrDefault(id));
                _replans.GetOrAdd(id, _ => new()).Enqueue(status);
                if (response != null) return response;
                using var body = JsonDocument.Parse(text);
                var audio = body.RootElement.GetProperty("selected_tracks").TryGetProperty("audio", out var track) &&
                    track.ValueKind == JsonValueKind.Object ? track.GetProperty("index").GetInt32() : 0;
                return Json(Decision(id, _plans[id], audio));
            }
            if (request.Method == HttpMethod.Delete)
            {
                if (BeforeStop is { } beforeStop)
                {
                    HeldStop = await request.Content!.ReadAsStringAsync(ct);
                    await beforeStop(ct);
                }
                Interlocked.Increment(ref _stops);
                return Json(new { outcome = "stopped" });
            }
            return Json(new { items = Array.Empty<object>(), settings = Array.Empty<object>(), profiles = Array.Empty<object>(), sections = Array.Empty<object>() });
        }

        private (int Status, HttpResponseMessage? Response) Answer(string session, string? state)
        {
            var (status, type, title) = state switch
            {
                null => (200, "", ""),
                "missing" => (404, "not_found", "Not found"),
                "unavailable" => (503, "dependency_unavailable", "Dependency unavailable"),
                var code => (410, code, "Playback session ended"),
            };
            if (status == 200) return (status, null);
            // A definite answer: from here on a load of this attempt's URL would be a reopen of a dead attempt.
            if (status is 404 or 410) { origin.Block(session); proxy.Block(session); }
            return (status, new HttpResponseMessage((HttpStatusCode)status)
            {
                Content = new StringContent(JsonSerializer.Serialize(new
                {
                    type = "https://siloserver.org/docs/api/v2/problems/" + type, title, status,
                    detail = "Synthetic answer.", instance = "urn:silo:request:1", reason = EndReasons.GetValueOrDefault(session),
                }, new JsonSerializerOptions { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull }),
                    Encoding.UTF8, "application/problem+json"),
            });
        }

        private object Decision(string session, Plan plan, int audio)
        {
            var hls = plan.Delivery == Hls;
            var number = Interlocked.Increment(ref _plansIssued);
            return new
            {
                protocol_version = 3, outcome = "playable", session_id = session,
                playback_plan = new
                {
                    plan_id = "fixture-plan-" + number, plan_attempt_key = "fixture-key-" + number, session_id = session,
                    effective_media_file_id = plan.FileId, delivery = plan.Delivery, active_quality = "original",
                    stream = new
                    {
                        url = hls ? plan.Media.Origin + "/stream/transcode/" + session + "/master.m3u8" : plan.Media.Url(session),
                        protocol = hls ? "hls" : "http_progressive",
                    },
                    timeline = new { can_seek_anywhere = true, source_start_seconds = plan.SourceStart },
                    source = new { bitrate_kbps = 1536, duration_seconds = 1200 },
                    selected_tracks = new { audio = new { id = $"file:{plan.FileId}:audio:{audio}", index = audio } },
                    subtitle = plan.BurnIn ? (object)new
                    {
                        mode = "burn_in", track_id = "file:42:subtitle:0",
                        inventory = new[] { new { track_id = "file:42:subtitle:0", combined_index = 0,
                            source = "embedded", stream_index = 2, delivery = "burn_in_only" } },
                    } : new { mode = "off", inventory = Array.Empty<object>() },
                },
            };
        }

        private static HttpResponseMessage Json(object value) => new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json") };
    }
}
