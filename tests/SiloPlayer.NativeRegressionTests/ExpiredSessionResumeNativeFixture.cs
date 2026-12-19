using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using SiloPlayer;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Services;
using SiloPlayer.Helpers;
using SiloPlayer.Player;
using SiloPlayer.Services;
using SiloPlayer.ViewModels;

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
        var local = settings.Load(); local.SiloCastEnabled = false; settings.Save(local);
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
            window.AppWindow.Move(new(-20000, -20000)); window.AppWindow.ResizeClient(new(1280, 720)); window.AppWindow.Show(false);
            await Task.Delay(120);
            var fixture = new Fixture(service, provider, auth, api, wire, origin, proxy, root);

            await fixture.ProgressFirstWhilePausedAsync();
            await fixture.MediaFailureWhilePausedAsync();
            await fixture.ResumeDuringRejectedReplanAsync();
            await fixture.CompletedAudiobookKeepaliveAsync(20);
            await fixture.CompletedAudiobookKeepaliveAsync(24); // Catalog runs four seconds past the WAV.
            await fixture.MediaFirstAsync("direct-origin-404", hls: false, proxyNode: false, MediaServer.Refusal.NotFound);
            await fixture.MediaFirstAsync("direct-proxy-410-then-control-404", hls: false, proxyNode: true, MediaServer.Refusal.Gone);
            await fixture.MediaFirstAsync("hls-origin-404", hls: true, proxyNode: false, MediaServer.Refusal.NotFound);
            await fixture.MediaFirstAsync("hls-503-then-404", hls: true, proxyNode: false, MediaServer.Refusal.NotFound, replanAnswers: ["unavailable", "missing"]);
            await fixture.DirectUnavailableThenMissingAsync();
            await fixture.FinalEndAsync("direct-proxy-410-admin-ended", hls: false, "playback_session_ended", "Playback ended");
            await fixture.FinalEndAsync("hls-paused-timeout", hls: true, "playback_session_paused_timeout", "Playback stopped because it was paused for too long.");
            await fixture.ConcurrentAndLateKeepaliveAsync();
            await fixture.StaleReplanAnswerAsync();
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

        internal async Task CompletedAudiobookKeepaliveAsync(int duration)
        {
            var name = $"completed-audiobook-keepalive-{duration}";
            var run = await BeginAsync(name, hls: false, proxyNode: false, cut: false, audiobookDuration: duration);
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
                using var start = JsonDocument.Parse(wire.StartBodies.Last());
                Check(start.RootElement.GetProperty("progress_persistence").GetString() == "client",
                    name + ": replacement enabled server-side file progress.");
            }
            var beforeClose = wire.BookPositions.Count;
            await EndAsync(run);
            Check(wire.BookPositions.Count > beforeClose && wire.BookPositions.Skip(completedWrites).All(ms => ms == duration * 1000),
                name + ": recovery or close failed to save the completed position.");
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
        internal async Task FinalEndAsync(string name, bool hls, string code, string notice)
        {
            var run = await BeginAsync(name, hls, proxyNode: !hls, cut: true);
            var stops = wire.Stops;
            // HLS: only the recovery replan answers, so the leave provably comes from that check, not a keepalive report.
            if (hls) wire.QueueReplan(run.SessionId, code);
            else wire.End(run.SessionId, code);
            run.Media.Refuse(run.SessionId, hls ? MediaServer.Refusal.NotFound : MediaServer.Refusal.Gone);

            await Until(() => service.State == PlayerState.Idle, 30, name + ": the final 410 did not leave the player.");
            var toast = (FrameworkElement)root.FindName("ToastHost");
            await Until(() => Descendants(toast).OfType<TextBlock>().Any(text => text.Text == notice), 3, name + ": the end's notice was not shown.");
            await Task.Delay(1500);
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

        private async Task<Case> BeginAsync(string name, bool hls, bool proxyNode, bool cut, int? audiobookDuration = null)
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
            manager.UseWatchDetail(new()
            {
                ContentId = "fixture-episode", Type = audiobookDuration.HasValue ? "audiobook" : "episode",
                Versions = [new() { FileId = 42, Duration = audiobookDuration ?? 1200, Bitrate = 1536, Container = "mkv", CodecVideo = "h264", CodecAudio = "aac",
                    AudioTracks = [new() { Language = "eng", Default = true }] }],
            });
            manager.LeavesOnPausedTimeout = !audiobookDuration.HasValue;
            // PlayCoreAsync subscribes the same handlers; this fixture installs the manager directly.
            manager.SessionEnded += (Action<string, PlaybackSessionEndReason>)Delegate.CreateDelegate(typeof(Action<string, PlaybackSessionEndReason>),
                service, typeof(PlayerService).GetMethod("OnPlaybackSessionEnded", Flags)!);
            manager.ProgressReportingFailed += (Action<string>)Delegate.CreateDelegate(typeof(Action<string>), service,
                typeof(PlayerService).GetMethod("OnProgressReportingFailed", Flags)!);
            var starts = wire.Starts;
            // The WAV has one audio stream; the player verifies its selection on load. Non-default indices: unit tests.
            var session = await manager.StartSessionAsync(42, 0, forceStartPosition: true, audioTrackIndex: 0,
                disableProgressPersistence: audiobookDuration.HasValue);
            var sessionId = manager.SessionId!;
            if (cut) media.Cut(sessionId, CutSeconds);
            Call(service, "EnsureMpvInitialized");
            var mpv = (MpvPlayer)Field(service, "_mpv")!;
            mpv.SetProperty("ao", "null");
            Set(service, "_playbackManager", manager);
            Property(service, "ContentId", "fixture-episode"); Property(service, "Versions", manager.WatchDetail!.Versions);
            if (audiobookDuration is int duration)
            {
                Property(service, "IsAudiobook", true);
                Set(service, "_audiobookTotalDurationSeconds", (double)duration);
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
                var preparing = (Task)Call(service, "PreparePlaybackTransportAsync", session, manager.WatchDetail.Versions[0], manager.StreamUrl!, 0d, CancellationToken.None)!;
                await preparing;
                prepared = preparing.GetType().GetProperty("Result")!.GetValue(preparing)!;
            }
            Call(service, "ApplyPreparedTransport", prepared); Call(service, "BeginMpvLoad", prepared, false);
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
        internal sealed record Plan(string Delivery, MediaServer Media);
        internal Plan? NextPlan;
        private readonly ConcurrentDictionary<string, Plan> _plans = new();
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
        internal ConcurrentQueue<long> BookPositions { get; } = new();
        internal TaskCompletionSource StartHeld { get; private set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource ReplanHeld { get; private set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal void Expire(string session) => _control[session] = "missing";
        internal void Unavailable(string session) => _control[session] = "unavailable";
        internal void End(string session, string code) => _control[session] = code;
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
            if (path.EndsWith("/capabilities") && path.Contains("/playback/"))
                return Json(new { allowed = true, state = "available", installation_id = "fixture-install", protocol_versions = new[] { 3 }, features = new[] { "fixed_media_file_v1", "paused_timeout_v1" } });
            var parts = path.Split('/');
            var id = parts.Length > 4 ? parts[4] : "";
            if (request.Method == HttpMethod.Post && path.EndsWith("/start"))
            {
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
                using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
                var item = body.RootElement.GetProperty("items")[0];
                BookPositions.Enqueue(item.GetProperty("position_ms").GetInt64());
                return Json(new
                {
                    items = new[] { new { index = 0, media_item_id = item.GetProperty("media_item_id").GetString(), status = "success" } },
                    summary = new { total = 1, succeeded = 1, failed = 0 },
                });
            }
            if (request.Method == HttpMethod.Post && path.EndsWith("/progress"))
            {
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
            if (request.Method == HttpMethod.Delete) { Interlocked.Increment(ref _stops); return Json(new { outcome = "stopped" }); }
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
                Content = new StringContent($"{{\"type\":\"https://siloserver.org/docs/api/v2/problems/{type}\",\"title\":\"{title}\",\"status\":{status},\"detail\":\"Synthetic answer.\",\"instance\":\"urn:silo:request:1\"}}",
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
                    effective_media_file_id = 42, delivery = plan.Delivery, active_quality = "original",
                    stream = new
                    {
                        url = hls ? plan.Media.Origin + "/stream/transcode/" + session + "/master.m3u8" : plan.Media.Url(session),
                        protocol = hls ? "hls" : "http_progressive",
                    },
                    timeline = new { can_seek_anywhere = true },
                    source = new { bitrate_kbps = 1536, duration_seconds = 1200 },
                    selected_tracks = new { audio = new { id = "file:42:audio:" + audio, index = audio } },
                    subtitle = new { mode = "off", inventory = Array.Empty<object>() },
                },
            };
        }

        private static HttpResponseMessage Json(object value) => new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json") };
    }
}
