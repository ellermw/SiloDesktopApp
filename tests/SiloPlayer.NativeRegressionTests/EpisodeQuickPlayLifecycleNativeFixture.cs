using System.Net;
using System.Reflection;
using System.Runtime.InteropServices;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using SiloPlayer;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Catalog;
using SiloPlayer.Core.Models.Playback;
using SiloPlayer.Core.Services;
using SiloPlayer.Helpers;
using SiloPlayer.Player;
using SiloPlayer.Services;
using SiloPlayer.ViewModels;
using SiloPlayer.Views;

internal static partial class EpisodeQuickPlayNativeFixture
{
    internal static async Task VerifyReviewAsync(StackPanel parent)
    {
        await using var scope = new LifecycleScope(); await scope.ShowAsync();
        var failures = new List<string>();
        foreach (var (name, run) in new (string, Func<Task>)[]
        {
            ("transport owner", () => VerifyTransportOwnerAsync(scope)),
            ("shuffle creation failures", () => VerifyShuffleFailuresAsync(scope)),
            ("shuffle solo admission", () => VerifyShuffleAdmissionAsync(scope)),
            ("shuffle admission gates", () => VerifyShuffleGatesAsync(scope)),
            ("viewer Next before shuffle creation", () => VerifyViewerNextOrderingAsync(scope)),
            ("shuffle advance during rejected replacement", () => VerifyRejectedShuffleAdvanceAsync(scope)),
            ("multipart EOF during shuffle creation", () => VerifyMultipartShuffleAsync(scope)),
            ("multipart EOF during canceled shuffle", () => VerifyMultipartShuffleAsync(scope, cancel: true)),
            ("multipart EOF queued before canceled shuffle", () => VerifyMultipartShuffleAsync(scope, cancel: true, queueFirst: true)),
            ("newer audiobook chapter during drain", () => VerifyAudiobookSeekOrderingAsync(scope, automatic: false)),
            ("audiobook chapter during EOF drain", () => VerifyAudiobookSeekOrderingAsync(scope, automatic: true)),
            ("scoped watch freshness", () => VerifyScopedWatchFreshnessAsync(scope)),
            ("scoped watch retry and prefetch", () => VerifyScopedWatchPreparationAsync(scope)),
            ("access refresh ownership", () => VerifyAccessRefreshAsync(scope)),
            ("ambiguous start is not recreated", () => VerifyAmbiguousStartAsync(scope)),
            ("superseded starts retain player state", () => VerifySupersededStateAsync(scope)),
            ("watch cancellation and resize/navigation", () => VerifyCancellationAsync(scope)),
            ("profile ownership across preparation awaits", () => VerifyPreparationOwnerAsync(scope)),
            ("newer viewer click", () => VerifyNewerIntentAsync(scope)),
            ("still click supersedes ordinary start", () => VerifyScopedSupersedesUnscopedAsync(scope)),
            ("ordinary start preserves accepted still click", () => VerifyUnscopedQueuesBehindScopedAsync(scope)),
            ("canceled queued successor", () => VerifyCanceledSuccessorAsync(scope)),
            ("close retires queued still action", () => VerifyCloseQueuedIntentAsync(scope)),
            ("loading overlay ownership", () => VerifyLoadingOverlayOwnershipAsync(scope)),
            ("attached room authority", () => VerifyRoomIntentAsync(scope)),
            ("rewatch accessible label", () => VerifyRewatchLabelAsync(parent)),
            ("hover/focus union", () => VerifyFocusUnionAsync(parent)),
        })
        {
            try { await run(); Program.Log("PASS: review regression " + name); }
            catch (Exception ex) { failures.Add(name + ": " + ex.Message); Program.Log("REVIEW RED: " + name + ": " + ex); }
            finally { await scope.ResetAsync(); }
        }
        Check(failures.Count == 0, string.Join(" | ", failures));
    }

    private static async Task VerifyShuffleFailuresAsync(LifecycleScope scope)
    {
        var failures = new List<string>();
        scope.Player.ShuffleFailed += failures.Add;
        try
        {
            var previousError = scope.Player.ErrorMessage;
            foreach (var status in new[] { HttpStatusCode.Conflict, HttpStatusCode.InternalServerError })
            {
                var first = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
                var second = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
                var calls = 0;
                scope.Wire.CreateShuffle = () => Interlocked.Increment(ref calls) == 1 ? first.Task : second.Task;
                var stale = scope.Player.StartShuffleAsync(new("library", "73"));
                await Until(() => calls == 1);
                using var cancel = new CancellationTokenSource();
                var current = scope.Player.StartShuffleAsync(new("library", "74"), cancel.Token);
                try
                {
                    await Until(() => calls == 2);
                    first.SetResult(new(status) { Content = new StringContent("{}") });
                    await stale.WaitAsync(TimeSpan.FromSeconds(3));
                    Check(!current.IsCompleted && failures.Count == 0 && scope.Player.ErrorMessage == previousError,
                        $"Superseded shuffle published {status} while the new creation was pending.");
                }
                finally { cancel.Cancel(); await current; }
            }
            using var caller = new CancellationTokenSource();
            scope.Wire.CreateShuffle = () => throw new TaskCanceledException("Response body timed out.", new TimeoutException());
            await scope.Player.StartShuffleAsync(new("library", "73"), caller.Token);
            Check(!caller.IsCancellationRequested && failures.Count == 1 && !string.IsNullOrEmpty(failures[0]) &&
                scope.Player.ErrorMessage == failures[0], "An active shuffle delivery timeout did not report exactly one failure.");
        }
        finally { scope.Player.ShuffleFailed -= failures.Add; }
    }

    private static Task<HttpResponseMessage> CreatedShuffle(string id, string library = "73") => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Created)
    {
        Content = System.Net.Http.Json.JsonContent.Create(new
        {
            id, scope = new { kind = "library", id = library },
            current = new { content_id = id }, next = new { content_id = id + "-next" }
        })
    });

    private static async Task VerifyShuffleAdmissionAsync(LifecycleScope scope)
    {
        var profile = "shuffle-" + Guid.NewGuid().ToString("N");
        scope.Auth.SelectProfile(profile, profile: new() { Id = profile, Name = "Shuffle fixture" });
        var store = typeof(PlayerService).Assembly.GetType("SiloPlayer.Services.RecentPartyStore")!;
        const BindingFlags hidden = BindingFlags.NonPublic | BindingFlags.Static;
        var path = (string)store.GetMethod("PathFor", hidden)!.Invoke(null, [scope.Client, scope.Auth, null])!;
        Check(!File.Exists(path), "Synthetic quick-play authority already has party history.");
        scope.Wire.AcceptStart = true;
        scope.Wire.CreateShuffle = () => CreatedShuffle("playing");
        await scope.Player.StartShuffleAsync(new("library", "73"));
        var original = scope.Player.ActiveShuffle;
        var manager = scope.Player.Manager;
        Check(original?.Id == "playing" && manager?.CurrentSession != null && scope.Player.ShuffleNext?.ContentId == "playing-next",
            "An admitted shuffle did not take ownership of playback.");
        ContentDialog? prompt = null;
        Task WaitForPrompt() => Until(() => (prompt = VisualTreeHelper.GetOpenPopupsForXamlRoot(scope.Window.Content.XamlRoot)
            .SelectMany(p => new[] { p.Child }.Concat(Descendants<ContentDialog>(p.Child))).OfType<ContentDialog>()
            .FirstOrDefault(d => d.Content is string text && text.Contains("ABC123"))) != null);
        try
        {
            var recent = new WatchTogetherRoomResponse { Room = new() { RoomId = "recent", Code = "ABC123" }, RoomAccessToken = "fixture-proof" };
            await (Task)store.GetMethod("RememberAsync")!.Invoke(null, [scope.Client, scope.Auth, recent, null])!;
            await (Task)store.GetMethod("MarkPresenceAsync", hidden)!.Invoke(null, [scope.Client, scope.Auth, "recent", "fixture-proof", "lobby", false])!;
            scope.Wire.CreateShuffle = () => CreatedShuffle("candidate");
            var starting = scope.Player.StartShuffleAsync(new("library", "73"));
            await WaitForPrompt();
            var provisional = ReferenceEquals(original, scope.Player.ActiveShuffle);
            prompt!.Hide();
            prompt = null;
            await starting.WaitAsync(TimeSpan.FromSeconds(5));
            Check(provisional && ReferenceEquals(original, scope.Player.ActiveShuffle) && ReferenceEquals(manager, scope.Player.Manager) &&
                scope.Player.ContentId == "playing" && scope.Player.ShuffleNext?.ContentId == "playing-next" && scope.Wire.Stops == 0,
                "Declining the recent-party prompt changed the playing shuffle or its next item.");

            scope.Wire.CreateShuffle = () => CreatedShuffle("confirmed", "74");
            starting = scope.Player.StartShuffleAsync(new("library", "74"));
            await WaitForPrompt();
            await scope.Player.ContinuePlayingNextAsync(PlaybackStartTrigger.Automatic).WaitAsync(TimeSpan.FromSeconds(5));
            Check(!starting.IsCompleted && scope.Player.ActiveShuffleId == "playing" && scope.Player.ContentId == "playing-next",
                "The outgoing shuffle did not auto-advance while solo confirmation was open.");
            Invoke(Descendants<Button>(prompt!).Single(button => button.Name == "PrimaryButton"));
            await starting.WaitAsync(TimeSpan.FromSeconds(5));
            prompt = null;
            Check(scope.Player.ActiveShuffleId == "confirmed" && scope.Player.ContentId == "confirmed" &&
                scope.Player.ActiveLibraryId == 74 && scope.Player.Manager?.CurrentSession != null,
                "The automatic continuation superseded the confirmed shuffle.");
        }
        finally { prompt?.Hide(); File.Delete(path); }
    }

    private static async Task VerifyShuffleGatesAsync(LifecycleScope scope)
    {
        scope.Wire.AcceptStart = true;
        scope.Wire.CreateShuffle = () => CreatedShuffle("queued");
        var gate = (SemaphoreSlim)GetField(scope.Player, "_transportRestartGate")!;
        await gate.WaitAsync();
        Task scoped, queued;
        try
        {
            scoped = scope.Player.PlayAsync("scoped", expectedContext: scope.Client.CaptureContext());
            await Until(() => (bool)GetField(scope.Player, "_playDrainPending")!);
            var reservation = GetField(scope.Player, "_viewerPlayReservation");
            queued = scope.Player.StartShuffleAsync(new("library", "73"));
            await Until(() => GetField(scope.Player, "_viewerPlayReservation") is { } next && !ReferenceEquals(next, reservation));
        }
        finally { gate.Release(); }
        await Task.WhenAll(scoped, queued).WaitAsync(TimeSpan.FromSeconds(5));
        Check(scope.Wire.Starts.Count == 2 && scope.Player.ContentId == "queued" && scope.Player.ActiveShuffleId == "queued",
            "The earlier scoped play retired its queued shuffle successor.");

        var manager = scope.Player.Manager;
        var coordinator = scope.Services.GetRequiredService<WatchTogetherCoordinator>();
        using var room = new WatchTogetherRoomViewModel(scope.Playback, scope.Client)
        {
            RoomId = "adopted", Room = new() { RoomId = "adopted", Phase = "lobby" }
        };
        scope.Wire.CreateShuffle = () => CreatedShuffle("blocked");
        await gate.WaitAsync();
        Task blocked;
        try
        {
            blocked = scope.Player.StartShuffleAsync(new("library", "73"));
            await Until(() => (bool)GetField(scope.Player, "_playDrainPending")!);
            coordinator.SetActiveRoom(room);
        }
        finally { gate.Release(); }
        await blocked.WaitAsync(TimeSpan.FromSeconds(5));
        Check(ReferenceEquals(coordinator.ActiveRoom, room) && ReferenceEquals(manager, scope.Player.Manager) &&
            scope.Player.ActiveShuffleId == "queued" && scope.Player.ContentId == "queued" && scope.Wire.Starts.Count == 2,
            "A shuffle committed after a lobby was adopted during transport drain.");
        coordinator.ClearActiveRoom();
    }

    private static async Task StartPlayingShuffleAsync(LifecycleScope scope)
    {
        scope.Wire.AcceptStart = true;
        scope.Wire.CreateShuffle = () => CreatedShuffle("playing");
        await scope.Player.StartShuffleAsync(new("library", "73"));
        Check(scope.Player.ActiveShuffleId == "playing" && scope.Player.Manager?.CurrentSession != null,
            "The outgoing shuffle did not start.");
    }

    private static async Task VerifyViewerNextOrderingAsync(LifecycleScope scope)
    {
        await StartPlayingShuffleAsync(scope);
        scope.Wire.HoldShuffleAdvance = true;
        var next = scope.Player.ContinuePlayingNextAsync(PlaybackStartTrigger.Viewer);
        await scope.Wire.BoundaryStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var creation = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        scope.Wire.CreateShuffle = () => creation.Task;
        var start = scope.Player.StartShuffleAsync(new("library", "74"));
        try
        {
            scope.Wire.ReleaseBoundary.TrySetResult();
            await next.WaitAsync(TimeSpan.FromSeconds(5));
            Check(!start.IsCompleted && scope.Player.ContentId == "playing" && scope.Wire.Starts.Count == 1,
                "An older viewer Next started while a newer shuffle was being created.");
        }
        finally { creation.TrySetResult(await CreatedShuffle("replacement", "74")); }
        await start.WaitAsync(TimeSpan.FromSeconds(5));
        Check(scope.Player.ActiveShuffleId == "replacement" && scope.Player.ContentId == "replacement" && scope.Wire.Starts.Count == 2,
            "An older viewer Next canceled the newer shuffle.");
    }

    private static async Task VerifyRejectedShuffleAdvanceAsync(LifecycleScope scope)
    {
        await StartPlayingShuffleAsync(scope);
        scope.Wire.HoldShuffleAdvance = true;
        var next = scope.Player.ContinuePlayingNextAsync(PlaybackStartTrigger.Automatic);
        await scope.Wire.BoundaryStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var manager = scope.Player.Manager;
        scope.Wire.CreateShuffle = () => CreatedShuffle("replacement", "74");
        using var cancel = new CancellationTokenSource();
        var gate = (SemaphoreSlim)GetField(scope.Player, "_transportRestartGate")!;
        await gate.WaitAsync();
        Task start;
        try
        {
            start = scope.Player.StartShuffleAsync(new("library", "74"), cancel.Token);
            await Until(() => (bool)GetField(scope.Player, "_playDrainPending")!);
            scope.Wire.ReleaseBoundary.TrySetResult();
            await next.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally { cancel.Cancel(); gate.Release(); }
        await start.WaitAsync(TimeSpan.FromSeconds(5));
        Check(ReferenceEquals(manager, scope.Player.Manager) && scope.Player.ContentId == "playing" &&
            scope.Player.ActiveShuffle?.Current.ContentId == "playing" && scope.Player.ShuffleNext?.ContentId == "playing-next",
            "The rejected replacement published a pick that had not started.");
        await scope.Player.RefreshShuffleNextAsync();
        Check(scope.Player.ShuffleNext?.ContentId == "playing-next", "Refresh skipped the server's unplayed pick.");
        var failures = new List<string>();
        scope.Player.ShuffleFailed += failures.Add;
        try { await scope.Player.PickAnotherShuffleItemAsync(); }
        finally { scope.Player.ShuffleFailed -= failures.Add; }
        Check(!scope.Player.CanPickAnotherShuffleItem && failures.Count == 1 && !string.IsNullOrEmpty(failures[0]),
            "Pick Another silently accepted the server's current item as skippable.");
        lock (scope.Wire.Requests)
            Check(!scope.Wire.Requests.Any(r => r.Path.EndsWith("/skip")), "Sent a skip for a deferred pick.");
        await scope.Player.ContinuePlayingNextAsync(PlaybackStartTrigger.Viewer);
        Check(scope.Player.CanPickAnotherShuffleItem, "Adopting the pick did not restore Pick Another.");
        Check(scope.Player.ContentId == "playing-next" && scope.Player.ActiveShuffle?.Current.ContentId == "playing-next" &&
            scope.Player.ShuffleNext?.ContentId == "playing", "Retry did not adopt the unplayed pick and its successor.");
    }

    private static async Task VerifyMultipartShuffleAsync(LifecycleScope scope, bool cancel = false, bool queueFirst = false)
    {
        var player = scope.Player;
        await StartPlayingShuffleAsync(scope);
        // The fixture serves file 42. Model it as the second file of a three-part title.
        player.Manager!.CurrentSession!.MediaFileId = 41;
        void EndPart()
        {
            player.Manager!.WatchDetail!.PlaybackVariants = [new() { Parts = [
                new() { PartIndex = 1, Versions = [new() { FileId = 41 }] },
                new() { PartIndex = 2, Versions = [new() { FileId = 42 }] },
                new() { PartIndex = 3, Versions = [new() { FileId = 43 }] }] }];
            var end = typeof(PlayerService).GetMethod("CaptureEpisodeEnd", Private)!.Invoke(player, ["end-file"]);
            typeof(PlayerService).GetMethod("ProcessClaimedMpvEnd", Private)!.Invoke(player, [end, 1200d, 1200d]);
        }
        var creation = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        scope.Wire.CreateShuffle = () => creation.Task;
        using var cancellation = new CancellationTokenSource();
        var start = player.StartShuffleAsync(new("library", "74"), cancellation.Token);
        EndPart();
        await Until(() => scope.Wire.Starts.Count == 2 && GetField(player, "_viewerPlayReservation") == null);
        Check(player.ActiveMediaFileId == 42 && player.ActiveShuffleId == "playing" && player.ActiveLibraryId == 73,
            "The automatic part did not retain the outgoing shuffle and library.");
        // The synthetic stream doesn't deliver FILE_LOADED. Settle its real
        // load claim, then model a transition to the fixture's playable file.
        void FinishLoad() => typeof(PlayerService).GetMethod("CompleteMpvLoadBusy", Private)!.Invoke(player,
            [GetField(player, "_mpvLoadBusyRevision")]);
        FinishLoad();
        if (cancel) player.Manager!.CurrentSession!.MediaFileId = 41;
        var gate = (SemaphoreSlim)GetField(player, "_transportRestartGate")!;
        await gate.WaitAsync();
        try
        {
            // Pause the native thread in the file check after it observed an
            // empty reservation but before it tries to publish its own start.
            using var resumeEof = new ManualResetEventSlim();
            Task? racingEof = null;
            if (cancel && !queueFirst)
            {
                var output = GetField(player, "_nativeOutputOwner")!;
                var current = output.GetType().GetProperty("SessionCurrent")!;
                var original = (Func<bool>)current.GetValue(output)!;
                var inspected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                current.SetValue(output, (Func<bool>)(() =>
                {
                    if (GetField(output, "PendingPart") != null && inspected.TrySetResult())
                        Check(resumeEof.Wait(TimeSpan.FromSeconds(5)), "Viewer did not reserve playback during EOF.");
                    return original();
                }));
                racingEof = Task.Run(EndPart);
                try { await inspected.Task.WaitAsync(TimeSpan.FromSeconds(5)); }
                finally { current.SetValue(output, original); }
            }
            var authority = (SemaphoreSlim)GetField(player, "_authoritySwitchGate")!;
            if (queueFirst) await authority.WaitAsync();
            try
            {
                if (queueFirst) await Task.Run(EndPart).WaitAsync(TimeSpan.FromSeconds(5));
                var automatic = GetField(player, "_viewerPlayReservation");
                if (queueFirst) Check(automatic != null, "Native EOF did not reserve the waiting part.");
                creation.SetResult(await CreatedShuffle("replacement", "74"));
                await Until(() => GetField(player, "_viewerPlayReservation") is { } next && !ReferenceEquals(automatic, next));
            }
            finally { if (queueFirst) authority.Release(); }
            await Until(() => (bool)GetField(player, "_playDrainPending")!);
            var reservation = GetField(player, "_viewerPlayReservation");
            if (racingEof != null)
            {
                resumeEof.Set();
                await racingEof.WaitAsync(TimeSpan.FromSeconds(5));
            }
            else if (!queueFirst) await Task.Run(EndPart).WaitAsync(TimeSpan.FromSeconds(5));
            Check(ReferenceEquals(reservation, GetField(player, "_viewerPlayReservation")),
                "A later multipart EOF stole the shuffle reservation.");
            if (cancel) cancellation.Cancel();
        }
        finally { gate.Release(); }
        await start.WaitAsync(TimeSpan.FromSeconds(5));
        if (cancel)
        {
            await Until(() => scope.Wire.Starts.Count == 3 && GetField(player, "_viewerPlayReservation") == null);
            FinishLoad();
            Check(player.ActiveShuffleId == "playing" && player.ContentId == "playing" && player.ActiveMediaFileId == 42 &&
                !player.IsSwitchingContent && !player.IsLoading, "Canceled shuffle stranded the outgoing multipart playback.");
            return;
        }
        Check(player.ActiveShuffleId == "replacement" && player.ContentId == "replacement" && scope.Wire.Starts.Count == 3,
            "Automatic multipart continuation retired the pending shuffle.");
    }

    private static async Task VerifyAudiobookSeekOrderingAsync(LifecycleScope scope, bool automatic)
    {
        var player = scope.Player;
        scope.Wire.AcceptStart = true;
        await player.PlayAsync("book", fromStart: true);
        // The synthetic stream does not emit FILE_LOADED. Model its current
        // input as part one, with the fixture's playable file as part three.
        typeof(PlayerService).GetMethod("CompleteMpvLoadBusy", Private)!.Invoke(player, [GetField(player, "_mpvLoadBusyRevision")]);
        player.Manager!.CurrentSession!.MediaFileId = 40;
        typeof(PlayerService).GetProperty("IsAudiobook")!.SetValue(player, true);
        typeof(PlayerService).GetProperty("Versions")!.SetValue(player, new List<FileVersion>
        {
            new() { FileId = 40, Duration = 120 }, new() { FileId = 41, Duration = 120 }, new() { FileId = 42, Duration = 120 }
        });
        SetField(player, "_audiobookTotalDurationSeconds", 360d);
        var gate = (SemaphoreSlim)GetField(player, "_transportRestartGate")!;
        await gate.WaitAsync();
        try
        {
            if (automatic) typeof(PlayerService).GetMethod("HandleMpvEndSignal", Private)!.Invoke(player, ["eof-reached"]);
            else player.SeekTo(130);
            await Until(() => GetField(player, "_playDrainPending") is true);
            player.SeekTo(250);
        }
        finally { gate.Release(); }
        await Until(() => GetField(player, "_viewerPlayReservation") == null);
        Check(scope.Wire.Starts.Count == 2 && scope.Wire.Watches.Last().Query.Contains("file_id=42") &&
            !scope.Wire.Watches.Any(uri => uri.Query.Contains("file_id=41")), "An older part target won the drain.");
    }

    private static async Task VerifyTransportOwnerAsync(LifecycleScope scope)
    {
        scope.Wire.AcceptStart = true;
        var manager = new PlaybackManager(scope.Playback, scope.Catalog, scope.Auth, scope.Client);
        manager.UseWatchDetail(new() { ContentId = "outgoing", Type = "episode", Versions = [new() { FileId = 42, Duration = 1200 }] });
        await manager.StartSessionAsync(42, 91);
        scope.Wire.AcceptStart = false;
        SetField(scope.Player, "_playbackManager", manager);
        typeof(PlayerService).GetProperty("ContentId")!.SetValue(scope.Player, "outgoing");
        scope.Player.SetState(PlayerState.Minimized);
        var gate = (SemaphoreSlim)GetField(scope.Player, "_transportRestartGate")!;
        await gate.WaitAsync();
        var pending = scope.Player.PlayAsync("departed", expectedContext: scope.Client.CaptureContext());
        try
        {
            await Task.Delay(60);
            Check((bool)GetField(scope.Player, "_switchingContent")!, "Outgoing EOF is unguarded while the transport drain waits.");
            typeof(PlayerService).GetMethod("HandleMpvEndSignal", Private)!.Invoke(scope.Player, ["end-file"]);
            await Task.Delay(40);
            Check(scope.Player.State == PlayerState.Minimized && ReferenceEquals(scope.Player.Manager, manager) && scope.Wire.Stops == 0,
                "Outgoing EOF closed playback while the successor was draining transport.");
            scope.Auth.SelectProfile("replacement", profile: new() { Id = "replacement", Name = "Replacement fixture" });
        }
        finally { gate.Release(); }
        await pending;
        Check(scope.Wire.Watches.Count == 0 && scope.Wire.Stops == 0 && ReferenceEquals(scope.Player.Manager, manager) &&
            !(bool)GetField(scope.Player, "_switchingContent")!,
            "Releasing the held transport drain retired outgoing playback or prepared work after the initiating profile departed.");
        CheckNoPlaybackRequests(scope, "replacement", "Transport drain issued a playback request under the replacement profile.");
    }

    private static async Task VerifyScopedWatchFreshnessAsync(LifecycleScope scope)
    {
        var freshness = (WatchDetailFreshness<WatchDetailResponse>)GetField(scope.Player, "_watchDetailFreshness")!;
        var saved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        freshness.TrackFinalSave("same-episode", saved.Task);
        var replay = scope.Player.PlayAsync("same-episode", expectedContext: scope.Client.CaptureContext());
        try
        {
            await Task.Delay(80);
            Check(scope.Wire.Watches.Count == 0 && !replay.IsCompleted, "Scoped /watch bypassed the pending final-save barrier.");
            scope.Wire.ResumePosition = 137;
            saved.TrySetResult();
            await replay;
            Check(scope.Wire.Starts.Single().GetProperty("start_position").GetDouble() == 137,
                "Scoped replay did not use the final saved position.");
        }
        finally { saved.TrySetResult(); }

        await scope.ResetAsync();
        scope.Wire.HoldWatch = "mutated-episode";
        var pending = scope.Player.PlayAsync("mutated-episode", expectedContext: scope.Client.CaptureContext());
        await scope.Wire.WatchStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
        ((UserStateRevision)GetField(scope.Player, "_userStateRevision")!).Advance("mutated-episode");
        scope.Wire.ReleaseWatch.TrySetResult();
        await pending;
        Check(scope.Wire.Watches.Count == 2 && scope.Wire.Starts.Count == 1,
            "Scoped /watch consumed a response invalidated by a racing progress/watched mutation.");
    }

    private static async Task VerifyScopedWatchPreparationAsync(LifecycleScope scope)
    {
        // Exercise both a failed initial prefetch and the delayed fallback
        // retry while retiring an actual outgoing playback session.
        foreach (var failures in new[] { 1, 2 })
        {
            await scope.ResetAsync();
            scope.Wire.AcceptStart = true;
            var manager = new PlaybackManager(scope.Playback, scope.Catalog, scope.Auth, scope.Client);
            manager.UseWatchDetail(new() { ContentId = "outgoing", Type = "episode", Versions = [new() { FileId = 42, Duration = 1200 }] });
            await manager.StartSessionAsync(42, 91);
            SetField(scope.Player, "_playbackManager", manager);
            typeof(PlayerService).GetProperty("ContentId")!.SetValue(scope.Player, "outgoing");
            scope.Player.SetState(PlayerState.Minimized);
            scope.Wire.Starts.Clear();
            scope.Wire.WatchFailuresRemaining = failures;
            var page = scope.MountSeries("retry-episode"); await Task.Delay(60); page.UpdateLayout();
            var play = ResumeButton((Panel)page.FindName("EpisodesPanel")); Invoke(play);
            await Until(() => play.IsEnabled && scope.Wire.Starts.Count == 1);
            Check(scope.Wire.Watches.Count == failures + 1 && scope.Wire.Stops == 1 &&
                scope.Player.ContentId == "retry-episode" && scope.Player.State == PlayerState.Expanded &&
                scope.Player.Manager?.CurrentSession != null && scope.Player.ErrorMessage == null,
                "A transient scoped /watch 400 after retiring playback did not recover through normal watch preparation.");
        }

        await scope.ResetAsync();
        scope.Wire.HoldWatch = "prefetched-episode";
        var prefetchedPage = scope.MountSeries(scope.Wire.HoldWatch); await Task.Delay(60); prefetchedPage.UpdateLayout();
        scope.Player.PrefetchWatchDetail(scope.Wire.HoldWatch, libraryId: 73);
        await scope.Wire.WatchStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
        var prefetchedPlay = ResumeButton((Panel)prefetchedPage.FindName("EpisodesPanel")); Invoke(prefetchedPlay);
        try
        {
            await Until(() => scope.Player.IsLoading);
            Check(scope.Wire.Watches.Count == 1, "Scoped playback duplicated the in-flight hover/detail /watch read.");
        }
        finally { scope.Wire.ReleaseWatch.TrySetResult(); }
        await Until(() => prefetchedPlay.IsEnabled && scope.Wire.Starts.Count == 1);
        Check(scope.Wire.Watches.Count == 1 && LibraryScoped(scope.Wire.Watches[0]) &&
            scope.Wire.Starts[0].GetProperty("start_position").GetDouble() == 91,
            "Scoped playback did not consume its matching library-scoped prefetch and normal resume position.");
    }

    private static async Task VerifyAccessRefreshAsync(LifecycleScope scope)
    {
        var page = scope.MountSeries("rendered-before-refresh"); await Task.Delay(80); page.UpdateLayout();
        var play = ResumeButton((Panel)page.FindName("EpisodesPanel"));
        scope.Client.InvalidateAccessContext();
        Invoke(play);
        await Until(() => scope.Wire.Starts.Count == 1 && play.IsEnabled);
        Check(scope.Wire.Watches.Count == 1, "An access refresh made a rendered Play button inert.");

        await scope.ResetAsync();
        scope.Wire.AcceptStart = true;
        page = scope.MountSeries("refresh-at-expanded"); await Task.Delay(80); page.UpdateLayout();
        play = ResumeButton((Panel)page.FindName("EpisodesPanel"));
        var refreshed = false;
        void OnStateChanged(PlayerState state)
        {
            if (state != PlayerState.Expanded) return;
            refreshed = true;
            scope.Client.InvalidateAccessContext();
        }
        scope.Player.StateChanged += OnStateChanged;
        try
        {
            Invoke(play);
            await Until(() => play.IsEnabled && scope.Wire.Starts.Count == 1);
            Check(refreshed && scope.Player.State == PlayerState.Expanded && scope.Player.Manager?.CurrentSession != null &&
                GetField(scope.Player, "_activeTransportPlan") != null,
                "An access-only refresh at Expanded silently abandoned the accepted scoped session.");
        }
        finally { scope.Player.StateChanged -= OnStateChanged; }

        await scope.ResetAsync();
        scope.Wire.AcceptStart = true;
        page = scope.MountSeries("refresh-at-queued-gate"); await Task.Delay(60); page.UpdateLayout();
        play = ResumeButton((Panel)page.FindName("EpisodesPanel"));
        var gate = (SemaphoreSlim)GetField(scope.Player, "_authoritySwitchGate")!;
        await gate.WaitAsync();
        try
        {
            Invoke(play);
            await Until(() => !play.IsEnabled);
            scope.Client.InvalidateAccessContext();
        }
        finally { gate.Release(); }
        await Until(() => play.IsEnabled);
        Check(scope.Wire.Starts.Count == 1 && scope.Player.State == PlayerState.Expanded && scope.Player.ErrorMessage == null,
            "An access refresh at the queued authority gate dropped accepted playback intent.");

        foreach (var boundary in new[] { "watch", "capability", "settings" })
        {
            foreach (var outgoing in new[] { false, true })
            {
                await scope.ResetAsync();
                scope.Wire.AcceptStart = true;
                if (outgoing)
                {
                    var manager = new PlaybackManager(scope.Playback, scope.Catalog, scope.Auth, scope.Client);
                    manager.UseWatchDetail(new() { ContentId = "outgoing", Type = "episode", Versions = [new() { FileId = 42, Duration = 1200 }] });
                    await manager.StartSessionAsync(42, 91);
                    SetField(scope.Player, "_playbackManager", manager);
                    typeof(PlayerService).GetProperty("ContentId")!.SetValue(scope.Player, "outgoing");
                    scope.Player.SetState(PlayerState.Minimized);
                    scope.Wire.Starts.Clear();
                }
                if (boundary == "watch") scope.Wire.HoldWatch = "refresh-during-preparation";
                else if (boundary == "capability") scope.Wire.HoldCapability = true;
                else scope.Wire.HoldSettings = true;
                page = scope.MountSeries("refresh-during-preparation"); await Task.Delay(60); page.UpdateLayout();
                play = ResumeButton((Panel)page.FindName("EpisodesPanel"));
                Invoke(play);
                try
                {
                    await (boundary == "watch" ? scope.Wire.WatchStarted.Task : scope.Wire.BoundaryStarted.Task).WaitAsync(TimeSpan.FromSeconds(3));
                    scope.Client.InvalidateAccessContext();
                }
                finally { scope.Wire.ReleaseWatch.TrySetResult(); scope.Wire.ReleaseBoundary.TrySetResult(); }
                await Until(() => play.IsEnabled);
                Check(scope.Wire.Starts.Count == 1 && scope.Player.State == PlayerState.Expanded &&
                    scope.Player.ErrorMessage == null && scope.Player.Manager?.CurrentSession != null &&
                    GetField(scope.Player, "_activeTransportPlan") != null,
                    $"An access-only refresh during {boundary} failed accepted playback (outgoing={outgoing}).");
                Check(scope.Wire.Watches.Count == (boundary == "watch" ? 2 : 1),
                    $"The retired {boundary} preparation did not retry its read with a fresh context.");
                Check(scope.Wire.Stops == (outgoing ? 1 : 0), "Access refresh stopped more than the outgoing session.");
            }
        }

        // Repeated refreshes must stop retrying with a useful message rather
        // than exposing internal context/owner exception strings.
        await scope.ResetAsync();
        scope.Wire.HoldWatch = "repeated-access-refresh";
        page = scope.MountSeries(scope.Wire.HoldWatch); await Task.Delay(60); page.UpdateLayout();
        play = ResumeButton((Panel)page.FindName("EpisodesPanel"));
        Invoke(play);
        try
        {
            await scope.Wire.WatchStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
            var releaseFirst = scope.Wire.ReleaseWatch;
            scope.Wire.WatchStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
            scope.Wire.ReleaseWatch = new(TaskCreationOptions.RunContinuationsAsynchronously);
            scope.Client.InvalidateAccessContext();
            releaseFirst.TrySetResult();
            await scope.Wire.WatchStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
            scope.Client.InvalidateAccessContext();
        }
        finally { scope.Wire.ReleaseWatch.TrySetResult(); }
        await Until(() => play.IsEnabled);
        Check(scope.Wire.Watches.Count == 2 && scope.Wire.Starts.Count == 0 && !scope.Player.IsLoading &&
            scope.Player.ErrorMessage == "Your access changed while preparing playback. Please try again.",
            "Repeated access refreshes leaked internal owner errors or retried without a bound.");
    }

    private static async Task VerifyAmbiguousStartAsync(LifecycleScope scope)
    {
        scope.Wire.AcceptStart = scope.Wire.HoldStart = true;
        var identity = scope.Client.CaptureIdentityContext();
        using var lifetime = new CancellationTokenSource();
        var pending = scope.Player.PlayAsync("ambiguous-start", cancellationToken: lifetime.Token,
            expectedIdentityContext: identity);
        try
        {
            await scope.Wire.BoundaryStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
            scope.Client.InvalidateAccessContext();
            // Model the delivery layer exhausting its own budget after dispatch,
            // without canceling the viewer's request or changing their identity.
            scope.Wire.ReleaseBoundary.TrySetCanceled();
            await pending.WaitAsync(TimeSpan.FromSeconds(3));
            Check(!lifetime.IsCancellationRequested && scope.Client.IsCurrentIdentityContext(identity) &&
                scope.Wire.Starts.Count == 1,
                "An ambiguous start cancellation after access refresh created a new playback attempt.");
            Check(!scope.Player.IsLoading && scope.Player.State == PlayerState.Idle && scope.Player.Manager == null &&
                GetField(scope.Player, "_activeTransportPlan") == null && scope.Player.ErrorMessage != null,
                "Ambiguous start delivery did not release preparation state and surface its failure.");
        }
        finally
        {
            scope.Wire.ReleaseBoundary.TrySetResult();
            lifetime.Cancel();
            await pending;
        }
    }

    private static async Task VerifySupersededStateAsync(LifecycleScope scope)
    {
        foreach (var scoped in new[] { false, true })
        {
            await scope.ResetAsync();
            scope.Player.SetState(PlayerState.Minimized);
            var states = new List<PlayerState>();
            void OnStateChanged(PlayerState state) => states.Add(state);
            scope.Player.StateChanged += OnStateChanged;
            scope.Wire.HoldWatch = "superseded-a";
            var first = scope.Player.PlayAsync("superseded-a", expectedContext: scoped ? scope.Client.CaptureContext() : null);
            await scope.Wire.WatchStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
            var releaseFirst = scope.Wire.ReleaseWatch;
            scope.Wire.HoldWatch = "successor-b";
            scope.Wire.WatchStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
            scope.Wire.ReleaseWatch = new(TaskCreationOptions.RunContinuationsAsynchronously);
            // Reserve the authority gate ahead of B, so A can finish cleanup
            // while B is accepted but cannot yet re-arm the EOF guard in core.
            var authorityGate = (SemaphoreSlim)GetField(scope.Player, "_authoritySwitchGate")!;
            var handoff = authorityGate.WaitAsync();
            var second = scope.Player.PlayAsync("successor-b", expectedContext: scoped ? scope.Client.CaptureContext() : null);
            var handoffReleased = false;
            try
            {
                await handoff.WaitAsync(TimeSpan.FromSeconds(3));
                await first;
                Check((bool)GetField(scope.Player, "_switchingContent")!,
                    "Superseded cleanup cleared the outgoing EOF guard before its successor entered core.");
                typeof(PlayerService).GetMethod("HandleMpvEndSignal", Private)!.Invoke(scope.Player, ["end-file"]);
                await Task.Delay(40);
                Check(!states.Contains(PlayerState.Idle) && scope.Player.State == PlayerState.Minimized,
                    "An outgoing EOF closed playback between superseded cleanup and successor core.");
                authorityGate.Release();
                handoffReleased = true;
                await scope.Wire.WatchStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
                await first;
                Check(!states.Contains(PlayerState.Idle) && scope.Player.State == PlayerState.Minimized && scope.Player.ContentId == "successor-b",
                    "A superseded start emitted global Idle or cleared the successor's playback identity.");
            }
            finally
            {
                if (!handoffReleased) _ = handoff.ContinueWith(_ => authorityGate.Release(), TaskScheduler.Default);
                releaseFirst.TrySetResult(); scope.Wire.ReleaseWatch.TrySetResult();
                await Task.WhenAll(first, second);
                scope.Player.StateChanged -= OnStateChanged;
            }
        }
    }

    private static async Task VerifyCancellationAsync(LifecycleScope scope)
    {
        foreach (var departure in new[] { "resize", "navigation" })
        {
            scope.Wire.HoldWatch = "pending-" + departure;
            scope.Wire.WatchStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
            scope.Wire.ReleaseWatch = new(TaskCreationOptions.RunContinuationsAsynchronously);
            var page = scope.MountSeries(scope.Wire.HoldWatch);
            await Task.Delay(80); page.UpdateLayout();
            var button = ResumeButton((Panel)page.FindName("EpisodesPanel"));
            Invoke(button); await scope.Wire.WatchStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
            await Until(() => scope.Player.IsLoading && scope.Overlay.Visibility == Visibility.Visible);
            if (departure == "resize")
            {
                page.Width = 520;
                scope.Window.AppWindow.ResizeClient(new(650, 900)); await Task.Delay(60);
                typeof(ItemDetailPage).GetMethod("BuildEpisodeRows", Private)!.Invoke(page, null);
                page.UpdateLayout();
                await Task.Delay(80);
                Check(!ReferenceEquals(button, ResumeButton((Panel)page.FindName("EpisodesPanel"))) &&
                    !button.IsEnabled && scope.Player.IsLoading && scope.Overlay.Visibility == Visibility.Visible && scope.Wire.Starts.Count == 0,
                    "A cosmetic grid rebuild canceled the accepted start instead of retaining its loading owner.");
                var startsBeforeRelease = scope.Wire.Starts.Count;
                scope.Wire.ReleaseWatch.TrySetResult();
                await Until(() => button.IsEnabled);
                Check(scope.Wire.Starts.Count == startsBeforeRelease + 1 && scope.Player.ContentId == "pending-resize",
                    "The accepted start did not reach session creation after the grid rebuild.");
            }
            else
            {
                scope.Frame.Navigate(typeof(Page));
                await Until(() => button.IsEnabled);
                await Task.Delay(80);
                Check(!scope.Player.IsLoading && !(bool)GetField(scope.Player, "_switchingContent")! && scope.Overlay.Visibility == Visibility.Collapsed,
                    "Navigation departure stranded loading/switching state or the actual shell overlay.");
            }
            scope.Wire.ReleaseWatch.TrySetResult(); scope.Wire.HoldWatch = null;
            await scope.Player.PlayAsync("successor-" + departure, expectedContext: scope.Client.CaptureContext());
            Check(scope.Wire.Starts.Count > 0 && !scope.Player.IsLoading, "Cancellation prevented a subsequent authorized playback request.");
            scope.Window.HideLoadingOverlay(GetField(scope.Window, "_loadingOverlayOwner")); await Task.Delay(40);
        }
    }

    private static async Task VerifyNewerIntentAsync(LifecycleScope scope)
    {
        scope.Wire.HoldWatch = "slow-a";
        var page = scope.MountSeries("slow-a", "new-b"); await Task.Delay(80); page.UpdateLayout();
        var buttons = Descendants<Button>((Panel)page.FindName("EpisodesPanel")).Where(button => AutomationProperties.GetName(button).StartsWith("Resume ")).ToArray();
        Invoke(buttons[0]); await scope.Wire.WatchStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
        var releaseOld = scope.Wire.ReleaseWatch;
        scope.Wire.HoldWatch = "new-b";
        scope.Wire.WatchStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        scope.Wire.ReleaseWatch = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Invoke(buttons[1]); await Task.Delay(180);
        var newerEntered = scope.Wire.Watches.Any(uri => uri.AbsolutePath.EndsWith("/new-b"));
        var successorLoading = scope.Player.IsLoading && scope.Overlay.Visibility == Visibility.Visible;
        releaseOld.TrySetResult();
        scope.Wire.ReleaseWatch.TrySetResult();
        await Until(() => buttons.All(button => button.IsEnabled));
        await Task.Delay(40);
        Check(newerEntered && successorLoading && scope.Overlay.Visibility == Visibility.Visible && scope.Wire.Starts.Count == 1 && scope.Player.ContentId == "new-b",
            "The newer card click waited for stale playback startup or older cleanup hid its loading/error surface.");
    }

    private static async Task VerifyScopedSupersedesUnscopedAsync(LifecycleScope scope)
    {
        var page = scope.MountSeries("new-scoped-episode"); await Task.Delay(60); page.UpdateLayout();
        var play = ResumeButton((Panel)page.FindName("EpisodesPanel"));
        scope.Wire.HoldWatch = "slow-unscoped";
        var first = scope.Player.PlayAsync(scope.Wire.HoldWatch);
        await scope.Wire.WatchStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
        var releaseOld = scope.Wire.ReleaseWatch;
        scope.Wire.HoldWatch = "new-scoped-episode";
        scope.Wire.WatchStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        scope.Wire.ReleaseWatch = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Invoke(play);
        try
        {
            // The successor must reach its own read while the ordinary start's
            // read is still held, and the ordinary request must never /start.
            await scope.Wire.WatchStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
            await first.WaitAsync(TimeSpan.FromSeconds(3));
            Check(scope.Wire.Starts.Count == 0 && scope.Player.ContentId == "new-scoped-episode" && scope.Player.IsLoading,
                "A still click failed to preempt the ordinary preparation before session/native startup.");
        }
        finally
        {
            releaseOld.TrySetResult(); scope.Wire.ReleaseWatch.TrySetResult();
            await first;
            await Until(() => play.IsEnabled);
        }
        Check(scope.Wire.Starts.Count == 1 && scope.Player.ContentId == "new-scoped-episode" &&
            scope.Wire.Watches.Count == 2 && LibraryScoped(scope.Wire.Watches[1]),
            "The superseded ordinary request reached /start or replaced the newer scoped episode.");
    }

    private static async Task VerifyUnscopedQueuesBehindScopedAsync(LifecycleScope scope)
    {
        scope.Wire.AcceptStart = true;
        scope.Wire.HoldWatch = "accepted-scoped-episode";
        var page = scope.MountSeries(scope.Wire.HoldWatch); await Task.Delay(60); page.UpdateLayout();
        var play = ResumeButton((Panel)page.FindName("EpisodesPanel")); Invoke(play);
        await scope.Wire.WatchStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
        var scopedIntent = (CancellationTokenSource)GetField(scope.Player, "_scopedViewerPlayCts")!;
        var ordinary = scope.Player.PlayAsync("queued-ordinary");
        try
        {
            await Task.Delay(60);
            Check(!scopedIntent.IsCancellationRequested && ReferenceEquals(GetField(scope.Player, "_scopedViewerPlayCts"), scopedIntent) &&
                !play.IsEnabled && !ordinary.IsCompleted && scope.Player.IsLoading &&
                scope.Player.ContentId == "accepted-scoped-episode" && scope.Wire.Watches.Count == 1 && scope.Wire.Starts.Count == 0,
                "An ordinary start canceled or cleared the accepted scoped intent instead of queuing behind it.");
        }
        finally { scope.Wire.ReleaseWatch.TrySetResult(); }
        await ordinary.WaitAsync(TimeSpan.FromSeconds(3));
        await Until(() => play.IsEnabled);
        Check(scope.Wire.Starts.Count == 2 && scope.Wire.Watches.Count == 2 &&
            scope.Wire.Watches[0].AbsolutePath.EndsWith("/accepted-scoped-episode") && LibraryScoped(scope.Wire.Watches[0]) &&
            scope.Wire.Watches[1].AbsolutePath.EndsWith("/queued-ordinary") &&
            scope.Player.ContentId == "queued-ordinary" && scope.Player.Manager?.CurrentSession != null && scope.Player.ErrorMessage == null,
            "The accepted still action did not start before its queued ordinary successor.");
    }

    private static async Task VerifyPreparationOwnerAsync(LifecycleScope scope)
    {
        foreach (var boundary in new[] { "watch", "capability", "settings", "start" })
        {
            await scope.ResetAsync();
            if (boundary == "watch") scope.Wire.HoldWatch = "pending-owner";
            else if (boundary == "capability") scope.Wire.HoldCapability = true;
            else if (boundary == "settings") scope.Wire.HoldSettings = true;
            else { scope.Wire.HoldStart = true; scope.Wire.AcceptStart = true; }
            var page = scope.MountSeries("pending-owner"); await Task.Delay(60); page.UpdateLayout();
            var play = ResumeButton((Panel)page.FindName("EpisodesPanel")); Invoke(play);
            await (boundary == "watch" ? scope.Wire.WatchStarted.Task : scope.Wire.BoundaryStarted.Task).WaitAsync(TimeSpan.FromSeconds(3));
            scope.Auth.SelectProfile("departed-profile", profile: new() { Id = "departed-profile", Name = "Replacement" });
            scope.Wire.ReleaseWatch.TrySetResult(); scope.Wire.ReleaseBoundary.TrySetResult();
            await Until(() => play.IsEnabled); await Task.Delay(60);
            Check(!scope.Player.IsLoading && !(bool)GetField(scope.Player, "_switchingContent")! && scope.Overlay.Visibility == Visibility.Collapsed &&
                GetField(scope.Player, "_activeTransportPlan") == null && scope.Player.State == PlayerState.Idle,
                $"Departed owner at {boundary} left loading/error/native startup state behind.");
            Check(scope.Wire.Watches.Count == 1 && scope.Wire.Starts.Count == (boundary == "start" ? 1 : 0),
                $"Departed owner at {boundary} issued replacement-profile playback preparation.");
            CheckNoPlaybackRequests(scope, "departed-profile", $"The {boundary} continuation issued playback requests for the replacement profile.");
            Program.Log("PASS: captured API owner survives the actual held " + boundary + " boundary.");
        }
    }

    private static async Task VerifyCanceledSuccessorAsync(LifecycleScope scope)
    {
        scope.Wire.HoldWatch = "abandoned-start";
        var page = scope.MountSeries("abandoned-start"); await Task.Delay(60); page.UpdateLayout();
        var play = ResumeButton((Panel)page.FindName("EpisodesPanel")); Invoke(play);
        await scope.Wire.WatchStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
        using var departed = new CancellationTokenSource(); departed.Cancel();
        var canceledSuccessor = scope.Player.PlayAsync("canceled-successor", cancellationToken: departed.Token);
        try
        {
            await Task.Delay(60);
            Check(!play.IsEnabled && scope.Player.IsLoading && scope.Wire.Starts.Count == 0 &&
                GetField(scope.Player, "_scopedViewerPlayCts") is CancellationTokenSource { IsCancellationRequested: false },
                "An already-canceled ordinary successor canceled the accepted scoped action.");
        }
        finally { scope.Frame.Navigate(typeof(Page)); }
        try { await canceledSuccessor.WaitAsync(TimeSpan.FromSeconds(3)); }
        catch (OperationCanceledException) { }
        await Until(() => play.IsEnabled); await Task.Delay(60);
        Check(!scope.Player.IsLoading && scope.Overlay.Visibility == Visibility.Collapsed && scope.Wire.Starts.Count == 0,
            "A canceled queued successor prevented the departed scoped request from hiding its own loading surface.");
        CheckAbandonedHandoff(scope);

        foreach (var departure in new[] { "cancellation", "profile" })
        {
            await scope.ResetAsync();
            scope.Wire.AcceptStart = true;
            var manager = new PlaybackManager(scope.Playback, scope.Catalog, scope.Auth, scope.Client);
            manager.UseWatchDetail(new() { ContentId = "outgoing", Type = "episode", Versions = [new() { FileId = 42, Duration = 1200 }] });
            await manager.StartSessionAsync(42, 91);
            scope.Wire.AcceptStart = false;
            scope.Wire.Starts.Clear();
            SetField(scope.Player, "_playbackManager", manager);
            SetField(scope.Player, "_activeTransportPlan", PlaybackTransportPlanner.Plan(manager.CurrentSession!));
            typeof(PlayerService).GetProperty("ContentId")!.SetValue(scope.Player, "outgoing");
            scope.Player.SetState(PlayerState.Minimized);

            scope.Wire.HoldWatch = "abandoned-scoped-start";
            var identity = scope.Client.CaptureIdentityContext();
            var first = scope.Player.PlayAsync(scope.Wire.HoldWatch, libraryId: 73, expectedIdentityContext: identity);
            await scope.Wire.WatchStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
            var gate = (SemaphoreSlim)GetField(scope.Player, "_authoritySwitchGate")!;
            var handoff = gate.WaitAsync();
            using var successorLifetime = new CancellationTokenSource();
            var second = scope.Player.PlayAsync("abandoned-scoped-successor", cancellationToken: successorLifetime.Token,
                expectedIdentityContext: identity);
            var handoffReleased = false;
            try
            {
                await handoff.WaitAsync(TimeSpan.FromSeconds(3));
                await first;
                Check(scope.Player.State == PlayerState.Minimized && scope.Player.Manager == null &&
                    (bool)GetField(scope.Player, "_switchingContent")!,
                    "The scoped successor did not reserve a hand-off after retiring outgoing playback.");
                if (departure == "cancellation") successorLifetime.Cancel();
                else scope.Auth.SelectProfile("departed-successor", profile: new() { Id = "departed-successor", Name = "Replacement" });
                gate.Release();
                handoffReleased = true;
                await second;
                await Task.Delay(60);
                Check(scope.Wire.Stops == 1 && scope.Wire.Starts.Count == 0 && scope.Wire.Watches.Count == 1 &&
                    !scope.Player.IsLoading && scope.Overlay.Visibility == Visibility.Collapsed,
                    $"The abandoned scoped successor ({departure}) changed sessions or stranded its loading surface.");
                CheckAbandonedHandoff(scope);
            }
            finally
            {
                if (!handoffReleased) _ = handoff.ContinueWith(_ => gate.Release(), TaskScheduler.Default);
                successorLifetime.Cancel();
                scope.Wire.ReleaseWatch.TrySetResult();
                await Task.WhenAll(first, second);
            }
        }
    }

    private static async Task VerifyCloseQueuedIntentAsync(LifecycleScope scope)
    {
        var page = scope.MountSeries("queued-before-close"); await Task.Delay(60); page.UpdateLayout();
        var play = ResumeButton((Panel)page.FindName("EpisodesPanel"));
        var gate = (SemaphoreSlim)GetField(scope.Player, "_authoritySwitchGate")!;
        await gate.WaitAsync();
        try
        {
            Invoke(play);
            await Until(() => !play.IsEnabled && GetField(scope.Player, "_scopedViewerPlayCts") != null);
            await scope.Player.CloseAsync().WaitAsync(TimeSpan.FromSeconds(3));
        }
        finally { gate.Release(); }

        var generationAfterClose = (long)GetField(scope.Player, "_playRequestGeneration")!;
        await Until(() => play.IsEnabled);
        Check(scope.Wire.Watches.Count == 0 && scope.Wire.Starts.Count == 0 &&
            (long)GetField(scope.Player, "_playRequestGeneration")! == generationAfterClose &&
            scope.Player.State == PlayerState.Idle && scope.Player.ContentId == null &&
            !scope.Player.IsLoading && GetField(scope.Player, "_scopedViewerPlayCts") == null,
            "A queued still action survived CloseAsync and prepared or restarted playback.");

        // Closing must retire the old intent, not disable future card actions.
        scope.Wire.AcceptStart = true;
        Invoke(play);
        await Until(() => play.IsEnabled && scope.Wire.Starts.Count == 1);
        Check(scope.Player.ContentId == "queued-before-close" && scope.Player.Manager?.CurrentSession != null,
            "CloseAsync prevented a newly accepted still action from starting playback.");
    }

    private static async Task VerifyLoadingOverlayOwnershipAsync(LifecycleScope scope)
    {
        // Owner-less compatibility calls may release only their own surface.
        scope.Window.ShowLoadingOverlay();
        await Until(() => scope.Overlay.Visibility == Visibility.Visible);
        scope.Window.HideLoadingOverlay();
        await Until(() => scope.Overlay.Visibility == Visibility.Collapsed);
        var firstOwner = new object();
        var successorOwner = new object();
        scope.Window.ShowLoadingOverlay(firstOwner);
        scope.Window.HideLoadingOverlay();
        scope.Window.ShowLoadingOverlay();
        await Task.Delay(40);
        Check(scope.Overlay.Visibility == Visibility.Visible && ReferenceEquals(GetField(scope.Window, "_loadingOverlayOwner"), firstOwner),
            "An owner-less call hid or took ownership of a scoped loading surface.");
        scope.Window.ShowLoadingOverlay(successorOwner);
        scope.Window.HideLoadingOverlay(firstOwner);
        await Task.Delay(40);
        Check(scope.Overlay.Visibility == Visibility.Visible && ReferenceEquals(GetField(scope.Window, "_loadingOverlayOwner"), successorOwner),
            "Retired cleanup hid the successor's loading surface.");
        scope.Window.ShowPlaybackError("Successor error", "Keep this error visible.");
        scope.Window.HideLoadingOverlay(successorOwner);
        scope.Window.HideLoadingOverlay();
        scope.Window.ShowLoadingOverlay();
        await Task.Delay(40);
        var errorState = (FrameworkElement)((FrameworkElement)scope.Window.Content).FindName("ErrorState");
        Check(scope.Overlay.Visibility == Visibility.Visible && errorState.Visibility == Visibility.Visible,
            "A stale or owner-less loading call replaced the successor's error surface.");
        await scope.ResetAsync();

        // Capture the production native callback without leaving the synthetic
        // player subscribed to asynchronous native events in other cases.
        typeof(PlayerService).GetMethod("WireMpvEvents", Private)!.Invoke(scope.Player, null);
        var restarted = (Action)GetField(scope.Player, "_mpvPlaybackRestartedHandler")!;
        typeof(PlayerService).GetMethod("UnwireMpvEvents", Private)!.Invoke(scope.Player, null);
        foreach (var successorError in new[] { false, true })
        {
            await scope.ResetAsync();
            using var lifetime = new CancellationTokenSource();
            var outgoingOwner = new object();
            SetField(scope.Player, "_mpvLoadingOverlayOwner", outgoingOwner);
            scope.Window.ShowLoadingOverlay(outgoingOwner);
            scope.Wire.HoldWatch = "scoped-overlay-owner";
            var pending = scope.Player.PlayAsync(scope.Wire.HoldWatch, cancellationToken: lifetime.Token,
                expectedIdentityContext: scope.Client.CaptureIdentityContext());
            try
            {
                await scope.Wire.WatchStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
                await Until(() => scope.Overlay.Visibility == Visibility.Visible);
                var requestOwner = GetField(scope.Player, "_playbackCts");
                restarted(); // The outgoing file produces its delayed first frame.
                scope.Window.ShowLoadingOverlay();
                await Task.Delay(40);
                Check(scope.Player.IsLoading && scope.Overlay.Visibility == Visibility.Visible &&
                    ReferenceEquals(GetField(scope.Window, "_loadingOverlayOwner"), requestOwner),
                    "Outgoing first output or an owner-less Show stole the pending quick play's loading surface.");
                if (successorError) scope.Window.ShowPlaybackError("Successor error", "Keep this error visible.");
                lifetime.Cancel();
                await pending;
                await Task.Delay(40);
                Check(!scope.Player.IsLoading && scope.Player.State == PlayerState.Idle &&
                    scope.Overlay.Visibility == (successorError ? Visibility.Visible : Visibility.Collapsed) &&
                    (!successorError || errorState.Visibility == Visibility.Visible),
                    "Canceled quick play stranded loading over Idle or hid a successor's error surface.");
            }
            finally
            {
                lifetime.Cancel();
                scope.Wire.ReleaseWatch.TrySetResult();
                await pending;
            }
        }

        await scope.ResetAsync();
        scope.Wire.AcceptStart = true;
        await scope.Player.PlayAsync("native-overlay-owner", expectedIdentityContext: scope.Client.CaptureIdentityContext());
        await Until(() => scope.Overlay.Visibility == Visibility.Visible);
        var nativeOwner = GetField(scope.Player, "_playbackCts");
        Check(nativeOwner != null && ReferenceEquals(GetField(scope.Player, "_mpvLoadingOverlayOwner"), nativeOwner) &&
            ReferenceEquals(GetField(scope.Window, "_loadingOverlayOwner"), nativeOwner),
            "BeginMpvLoad replaced the preparation surface's owner.");
        // Its first frame follows FILE_LOADED for this load (#138 ignores a restart before it). The synthetic load never
        // opens and mpv events are unwired here, so mark this load loaded as the FILE_LOADED handler does.
        var nativeOutput = GetField(scope.Player, "_nativeOutputOwner")!;
        nativeOutput.GetType().GetField("FileLoaded", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)!.SetValue(nativeOutput, true);
        restarted();
        await Until(() => scope.Overlay.Visibility == Visibility.Collapsed);
        scope.Window.ShowLoadingOverlay(nativeOwner);
        await Until(() => scope.Overlay.Visibility == Visibility.Visible);
        typeof(PlayerService).GetMethod("EnterPlaybackTerminalState", Private)!.Invoke(scope.Player,
            [new InvalidOperationException("Fixture interruption"), 91d, "fixture", true, null]); // restartSession (#72)
        await Until(() => scope.Overlay.Visibility == Visibility.Collapsed);
        scope.Window.ShowLoadingOverlay(nativeOwner);
        await Until(() => scope.Overlay.Visibility == Visibility.Visible);
        await scope.Player.CloseAsync();
        await Until(() => scope.Overlay.Visibility == Visibility.Collapsed);
    }

    private static void CheckAbandonedHandoff(LifecycleScope scope)
    {
        Check(scope.Player.State == PlayerState.Idle && scope.Player.ContentId == null && scope.Player.ActiveLibraryId == null &&
            scope.Player.Manager == null && !(bool)GetField(scope.Player, "_switchingContent")! &&
            GetField(scope.Player, "_activeTransportPlan") == null && !PlaybackConnectionService.For(scope.Playback).IsMediaActive,
            "An abandoned successor stranded the retired content identity, EOF guard, player state or media-active flag.");
    }

    private static async Task VerifyRoomIntentAsync(LifecycleScope scope)
    {
        scope.Wire.AcceptStart = true;
        var manager = new PlaybackManager(scope.Playback, scope.Catalog, scope.Auth, scope.Client);
        manager.UseWatchDetail(new() { ContentId = "room-a", Type = "episode", Versions = [new() { FileId = 42, Duration = 1200 }] });
        await manager.StartSessionAsync(42, 91);
        scope.Wire.AcceptStart = false;
        SetField(scope.Player, "_playbackManager", manager);
        typeof(PlayerService).GetProperty("ContentId")!.SetValue(scope.Player, "room-a");
        using var room = new WatchTogetherRoomViewModel(scope.Playback, scope.Client)
        {
            RoomId = "fixture-room", RoomToken = "synthetic-room",
            Room = new() { RoomId = "fixture-room", Phase = "playing", PlaybackState = "paused", SelectedContentId = "room-a",
                SelfCanManageRoom = false, SelfCanControlTransport = false, SelectionRevision = 4 },
            ConnectionState = "connected",
        };
        var coordinator = scope.Services.GetRequiredService<WatchTogetherCoordinator>(); coordinator.SetActiveRoom(room);
        Check(room.AttachedSessionId == manager.SessionId && scope.Player.IsWatchTogetherPlayback, "Fixture did not obtain a real coordinator attachment.");
        var starts = scope.Wire.Starts.Count;
        var navigation = scope.Services.GetRequiredService<NavigationService>(); var previousFrame = navigation.Frame;
        // Exercise the actual card/API/controller boundary without opening a
        // room socket; room-page navigation itself is covered by existing fixtures.
        navigation.Frame = null;
        async Task Click(string id)
        {
            var page = scope.MountSeries(id); await Task.Delay(60); page.UpdateLayout();
            var button = ResumeButton((Panel)page.FindName("EpisodesPanel")); Invoke(button); await Until(() => button.IsEnabled);
        }
        await Click("room-a");
        Check(room.NoticeMessage?.Contains("Only the host", StringComparison.Ordinal) == true && scope.Player.IsPaused,
            "Guest Play on the attached title bypassed the room controller's permission/pause boundary.");
        await Click("room-b");
        Check(scope.Wire.Starts.Count == starts && scope.Wire.Stops == 0 && scope.Player.ContentId == "room-a" &&
            room.AttachedSessionId == manager.SessionId && ReferenceEquals(coordinator.ActiveRoom, room),
            "An unrelated card locally replaced a real attached room session.");
        Check(scope.Wire.Suggestions == 1, "Guest episode intent did not enter the existing server-authorized suggestion path.");
        room.Room = new() { RoomId = "fixture-room", Phase = "playing", SelectedContentId = "room-a", SelectionRevision = 4, SelfCanManageRoom = true, SelfCanControlTransport = true };
        await Click("room-b");
        Check(scope.Wire.Suggestions == 2 && scope.Wire.Starts.Count == starts && scope.Wire.Stops == 0,
            "Host playing-room intent bypassed the existing detail suggestion path.");
        room.Room = new() { RoomId = "fixture-room", Phase = "lobby", SelectedContentId = "room-a", SelectionRevision = 4, SelfCanManageRoom = true };
        await Click("room-b");
        Check(scope.Wire.Stages.Count == 1 && scope.Wire.Stages[0].GetProperty("library_id").GetString() == "73" && room.Room.SelectedContentId == "room-b",
            "Host lobby intent did not stage the captured library through the existing authorized room API.");
        room.Room = new() { RoomId = "fixture-room", Phase = "lobby", SelectedContentId = "room-b", SelectionRevision = 4, SelectionMode = "vote", SelfCanManageRoom = true };
        await Click("room-b");
        Check(scope.Wire.Stages.Count == 1 && scope.Wire.Suggestions == 3, "Vote mode bypassed server suggestions through host staging.");

        room.Room = new() { RoomId = "fixture-room", Phase = "lobby", SelectedContentId = "lobby-original", SelectionRevision = 4, SelfCanManageRoom = true };
        // The authoritative playing->lobby snapshot legitimately stops A.
        // The pending card below must not cause another stop or local start.
        await scope.Player.CloseAsync();
        var stopsBeforeCanceled = scope.Wire.Stops;
        var original = room.Room;
        scope.Wire.HoldStage = true;
        var pendingPage = scope.MountSeries("cancelled-room-c"); await Task.Delay(60); pendingPage.UpdateLayout();
        var pending = ResumeButton((Panel)pendingPage.FindName("EpisodesPanel")); Invoke(pending);
        await scope.Wire.BoundaryStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
        scope.Frame.Navigate(typeof(Page)); await Until(() => pending.IsEnabled);
        scope.Wire.ReleaseBoundary.TrySetResult();
        Check(ReferenceEquals(room.Room, original) && scope.Wire.Starts.Count == starts && scope.Wire.Stops == stopsBeforeCanceled,
            "A departed room-card callback applied staged state or changed local playback.");
        navigation.Frame = previousFrame;
        coordinator.ClearActiveRoom();
    }

    private static async Task VerifyRewatchLabelAsync(StackPanel parent)
    {
        using var scope = new Fixture();
        var page = new ItemDetailPage { Width = 900, Height = 720 };
        page.ViewModel.Item = new() { ContentId = "series", Type = "series" };
        parent.Children.Add(page);
        try
        {
            foreach (var duration in new[] { 0d, 1200d })
            {
                var card = (FrameworkElement)typeof(ItemDetailPage).GetMethod("CreateEpisodeCard", Private)!.Invoke(page,
                    [new Episode { ContentId = "rewatch", Title = "Rewatch", Files = [new() { FileId = 42 }],
                        UserData = new() { Played = true, PositionSeconds = 91, DurationSeconds = duration } }, false])!;
                parent.Children.Add(card); await Task.Delay(40);
                Check(Descendants<Button>(card).Any(button => AutomationProperties.GetName(button).StartsWith("Resume ")),
                    "Positive rewatch progress has a Play label despite the normal resume request.");
                parent.Children.Remove(card);
            }
        }
        finally { parent.Children.Remove(page); }
    }

    private static async Task VerifyFocusUnionAsync(StackPanel parent)
    {
        using var scope = new Fixture();
        var page = new ItemDetailPage { Width = 900, Height = 720 };
        page.ViewModel.Item = new() { ContentId = "series", Type = "series" };
        var card = (Grid)typeof(ItemDetailPage).GetMethod("CreateEpisodeCard", Private)!.Invoke(page,
            [new Episode { ContentId = "focus", Title = "Focus", Files = [new() { FileId = 42 }] }, false])!;
        card.Width = 220;
        var outside = new Button { Content = "Outside fixture action" };
        parent.Children.Add(page); parent.Children.Add(card); parent.Children.Add(outside);
        try
        {
            await Task.Delay(60); card.UpdateLayout();
            var layer = card.Children.OfType<Grid>().Single();
            var exit = layer.GetType().GetMethod("OnOwnerPointerExited", Private);
            var enter = layer.GetType().GetMethod("OnOwnerPointerEntered", Private);
            Check(exit != null && enter != null, "The episode action layer lacks the combined pointer/focus visibility owner.");
            var play = Descendants<Button>(layer).Single(button => AutomationProperties.GetName(button).StartsWith("Play "));
            play.Focus(FocusState.Keyboard); await Task.Delay(30);
            exit!.Invoke(layer, [card, null]);
            Check(layer.Opacity == 1 && layer.IsHitTestVisible, "Pointer exit hid the actual keyboard-focused Play action.");
            enter!.Invoke(layer, [card, null]); outside.Focus(FocusState.Keyboard); await Task.Delay(30);
            Check(layer.Opacity == 1 && layer.IsHitTestVisible, "Focus departure hid actual actions while the pointer remained within the card.");
            exit.Invoke(layer, [card, null]); await Task.Delay(30);
            Check(layer.Opacity == 0 && !layer.IsHitTestVisible, "Actions did not hide after both hover and focus departed.");
        }
        finally { parent.Children.Remove(page); parent.Children.Remove(card); parent.Children.Remove(outside); }
    }

    // Watch reads carry backdrop_width as well since #144; the captured scope is the single library_id parameter.
    private static bool LibraryScoped(Uri watch) =>
        watch.Query.TrimStart('?').Split('&').Where(part => part.StartsWith("library_id=", StringComparison.Ordinal)).SequenceEqual(["library_id=73"]);

    /// <summary>
    /// A profile switch reloads the shell for the new profile (#81: MainWindow handles ProfileChanged), and those reads
    /// rightly carry its identity. What must never carry it is the departed play request's own work: its watch read,
    /// start, route events and the session's progress, replan or stop.
    /// </summary>
    private static void CheckNoPlaybackRequests(LifecycleScope scope, string profile, string message)
    {
        static bool Playback(string path) => path.StartsWith("/api/v2/watch/", StringComparison.Ordinal) ||
            path is "/api/v2/playback/start" or "/api/v2/playback/route-events" ||
            path.StartsWith("/api/v2/playback/fixture-session", StringComparison.Ordinal);
        lock (scope.Wire.Requests)
        {
            var leaked = scope.Wire.Requests.Where(request => request.Profile == profile && Playback(request.Path)).Select(request => request.Path).ToArray();
            Check(leaked.Length == 0, message + " [" + string.Join(", ", leaked) + "]");
        }
    }

    private static Button ResumeButton(DependencyObject host) => Descendants<Button>(host).First(button => AutomationProperties.GetName(button).StartsWith("Resume "));
    private static object? GetField(object target, string name) => target.GetType().GetField(name, Private)!.GetValue(target);
    private static void SetField(object target, string name, object? value) => target.GetType().GetField(name, Private)!.SetValue(target, value);

    internal static IAsyncDisposable CreateOwnedDispatcherShell() => new LifecycleScope();

    private sealed class LifecycleScope : IAsyncDisposable
    {
        private readonly FieldInfo _slot = typeof(App).GetField("_services", BindingFlags.Static | BindingFlags.NonPublic)!;
        private readonly object? _previousServices;
        private readonly object? _previousWindow;
        private bool _windowClosed;
        internal Wire Wire { get; } = new();
        internal SiloApiClient Client { get; }
        internal AuthService Auth { get; }
        internal PlaybackApi Playback { get; }
        internal CatalogApi Catalog { get; }
        internal ServiceProvider Services { get; }
        internal PlayerService Player { get; }
        internal MainWindow Window { get; }
        internal Frame Frame => (Frame)((FrameworkElement)Window.Content).FindName("ContentFrame");
        internal FrameworkElement Overlay => (FrameworkElement)((FrameworkElement)Window.Content).FindName("LoadingOverlay");
        internal LifecycleScope()
        {
            _previousServices = _slot.GetValue(null); _previousWindow = typeof(App).GetProperty(nameof(App.MainWindowInstance))!.GetValue(null);
            var http = new HttpClient(Wire); Client = new(http); Client.SetBaseUrl("https://quickplay.fixture.invalid");
            Auth = new(Client, new AuthApi(Client), credentialStore: null); Auth.SetCurrentUser(new() { Id = "fixture", Role = "user" });
            Auth.SelectProfile("fixture", profile: new() { Id = "fixture", Name = "Fixture" });
            Playback = new(Client); Catalog = new(Client);
            var settings = new SettingsService(Path.Combine(Program.ResultDirectory, "lifecycle-" + Guid.NewGuid().ToString("N")));
            var preferences = settings.Load(); preferences.SiloCastEnabled = false; settings.Save(preferences);
            Player = new(Playback, Catalog, Auth, Client, settings, new SettingsApi(Client));
            Services = new ServiceCollection().AddSingleton(Client).AddSingleton(Auth).AddSingleton(http).AddSingleton(settings)
                .AddSingleton(Playback).AddSingleton(Catalog).AddSingleton(Player)
                .AddSingleton<CredentialStore>().AddSingleton<AuthApi>().AddSingleton<SettingsApi>().AddSingleton<RequestsApi>().AddSingleton<MediaMaintenanceApi>()
                .AddSingleton<NotificationsApi>().AddSingleton<HistoryImportApi>().AddSingleton<WatchProvidersApi>().AddSingleton<RecommendationsApi>()
                .AddSingleton<CollectionsApi>().AddSingleton<EventChannelClient>().AddSingleton<ThemeService>().AddSingleton<AccessibilityService>()
                .AddSingleton<NavigationService>().AddSingleton<MainViewModel>().AddSingleton<SettingsViewModel>().AddSingleton<CardOverlayService>()
                .AddSingleton<UICustomizationService>().AddSingleton<ToastService>().AddSingleton<EpisodeSpoilerPreferences>()
                .AddSingleton<SiloPlayer.Services.SiloCast.SiloCastReceiverService>().AddSingleton<WatchTogetherCoordinator>()
                .AddSingleton(new ImageService(Path.Combine(Program.ResultDirectory, "lifecycle-images-" + Guid.NewGuid().ToString("N"))))
                .AddSingleton<ItemDetailPrefetchCache>().AddTransient<ItemDetailViewModel>().AddTransient<WatchTogetherRoomViewModel>().BuildServiceProvider();
            _slot.SetValue(null, Services); Window = new(); typeof(App).GetProperty(nameof(App.MainWindowInstance))!.SetValue(null, Window);
            Window.Closed += (_, _) => _windowClosed = true;
            var nav = (NavigationView)((FrameworkElement)Window.Content).FindName("NavView");
            nav.Loaded -= (RoutedEventHandler)typeof(MainWindow).GetMethod("NavView_Loaded", Private)!.CreateDelegate(typeof(RoutedEventHandler), Window);
        }
        internal async Task ShowAsync()
        {
            Window.AppWindow.Move(new(-20000, -20000)); Window.AppWindow.ResizeClient(new(1100, 900)); Window.AppWindow.Show(false);
            await Task.Delay(80);
            await Services.GetRequiredService<EpisodeSpoilerPreferences>().EnsureLoadedAsync();
            await Services.GetRequiredService<UICustomizationService>().EnsureLoadedAsync();
            EnsureNativeResolver(); var mpv = new MpvPlayer(); mpv.Initialize(16, 16); mpv.SetProperty("ao", "null"); SetField(Player, "_mpv", mpv);
        }
        internal ItemDetailPage MountSeries(params string[] episodes)
        {
            var page = new ItemDetailPage { Width = 900, Height = 720 };
            page.ViewModel.Item = new() { ContentId = "series", Type = "series" };
            // A series shows its episode grid only with exactly one season (#69); several show the season picker.
            page.ViewModel.Seasons.Add(new() { ContentId = "season-1", SeasonNumber = 1, Title = "Season 1", EpisodeCount = episodes.Length });
            typeof(ItemDetailViewModel).GetProperty("LibraryId")!.SetValue(page.ViewModel, 73);
            SetField(page, "_currentContentId", "series"); SetField(page, "_navigationCts", new CancellationTokenSource());
            foreach (var id in episodes) page.ViewModel.Episodes.Add(new() { ContentId = id, Title = id,
                Files = [new() { FileId = 42 }], UserData = new() { PositionSeconds = 91, DurationSeconds = 1200 } });
            Frame.Content = page;
            ((FrameworkElement)page.FindName("ContentScroll")).Visibility = Visibility.Visible;
            // The app paints the item (UpdateUI -> UpdateBackdropHeight) before its episodes load, which moves the empty
            // episode section into the TV viewport. Built first, the cards were moved when the page loaded, and each
            // card's Unloaded retired its still action: the Resume button stayed enabled but did nothing.
            typeof(ItemDetailPage).GetMethod("UpdateBackdropHeight", Private)!.Invoke(page, null);
            typeof(ItemDetailPage).GetMethod("BuildEpisodeRows", Private)!.Invoke(page, null);
            return page;
        }
        internal async Task ResetAsync()
        {
            Wire.ReleaseWatch.TrySetResult(); Wire.ReleaseBoundary.TrySetResult();
            Frame.Navigate(typeof(Page)); Services.GetRequiredService<WatchTogetherCoordinator>().ClearActiveRoom();
            Services.GetRequiredService<NavigationService>().Frame = Frame;
            await Player.CloseAsync();
            Wire.HoldWatch = null; Wire.HoldCapability = Wire.HoldSettings = Wire.HoldStart = Wire.HoldStage = Wire.AcceptStart = false;
            Wire.CreateShuffle = null;
            Wire.HoldShuffleAdvance = false;
            Wire.ResumePosition = 91; Wire.WatchFailuresRemaining = 0;
            Wire.WatchStarted = new(TaskCreationOptions.RunContinuationsAsynchronously); Wire.ReleaseWatch = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Wire.BoundaryStarted = new(TaskCreationOptions.RunContinuationsAsynchronously); Wire.ReleaseBoundary = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Wire.Watches.Clear(); Wire.Starts.Clear(); Wire.Stages.Clear(); Wire.Requests.Clear(); Wire.Stops = Wire.Suggestions = 0;
            Auth.SelectProfile("fixture", profile: new() { Id = "fixture", Name = "Fixture" });
            await Services.GetRequiredService<EpisodeSpoilerPreferences>().EnsureLoadedAsync();
            await Services.GetRequiredService<UICustomizationService>().EnsureLoadedAsync();
            Window.AppWindow.ResizeClient(new(1100, 900)); Window.HideLoadingOverlay(GetField(Window, "_loadingOverlayOwner")); await Task.Delay(30);
        }
        public async ValueTask DisposeAsync()
        {
            Wire.ReleaseWatch.TrySetResult(); Wire.ReleaseBoundary.TrySetResult();
            try
            {
                // The native host closes its windows on an unhandled XAML error.
                // Reading Window.Content after that would mask the original failure.
                if (!_windowClosed) Frame.Navigate(typeof(Page));
                Services.GetRequiredService<WatchTogetherCoordinator>().ClearActiveRoom();
                await Player.CloseAsync();
                await Services.GetRequiredService<SiloPlayer.Services.SiloCast.SiloCastReceiverService>().ShutdownAsync();
                // Drain queued shell/player paint while the native window and its provider are alive.
                if (!_windowClosed) await Task.Delay(100);
                if (!_windowClosed)
                {
                    SetField(Window, "_receiverShutdownComplete", true);
                    Window.Close();
                    await Task.Delay(100);
                }
            }
            finally
            {
                try { await Services.DisposeAsync(); }
                finally
                {
                    typeof(App).GetProperty(nameof(App.MainWindowInstance))!.SetValue(null, _previousWindow);
                    _slot.SetValue(null, _previousServices);
                }
            }
        }
    }
    private static bool _nativeResolverSet;
    private static void EnsureNativeResolver()
    {
        if (_nativeResolverSet) return;
        _nativeResolverSet = true;
        NativeLibrary.SetDllImportResolver(typeof(MpvPlayer).Assembly, (name, _, _) => name == "libmpv-2.dll"
            ? NativeLibrary.Load(Path.Combine(Program.AppDirectory, name)) : IntPtr.Zero);
    }
}
