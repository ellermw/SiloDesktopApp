using System.Reflection;
using System.Runtime.InteropServices;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using SiloPlayer;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Catalog;
using SiloPlayer.Core.Models.Playback;
using SiloPlayer.Core.Services;
using SiloPlayer.Helpers;
using SiloPlayer.Messaging;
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
            ("scoped watch freshness", () => VerifyScopedWatchFreshnessAsync(scope)),
            ("scoped watch retry and prefetch", () => VerifyScopedWatchPreparationAsync(scope)),
            ("access refresh ownership", () => VerifyAccessRefreshAsync(scope)),
            ("ambiguous start is not recreated", () => VerifyAmbiguousStartAsync(scope)),
            ("superseded starts retain player state", () => VerifySupersededStateAsync(scope)),
            ("watch cancellation and resize/navigation", () => VerifyCancellationAsync(scope)),
            ("profile ownership across preparation awaits", () => VerifyPreparationOwnerAsync(scope)),
            ("out-of-order solo confirmation", () => VerifySoloConfirmationOrderAsync(scope)),
            ("solo confirmation during autoplay", () => VerifySoloConfirmationOrderAsync(scope, SoloRace.Autoplay)),
            ("solo confirmation during multipart EOF", () => VerifySoloConfirmationOrderAsync(scope, SoloRace.VideoPart)),
            ("multipart resume, stop and completion", () => VerifyMultipartTimelineAsync(scope)),
            ("scoped multipart resume and handoff use the server's edition", () => VerifyScopedMultipartAsync(scope)),
            ("multipart version switching and session recovery", () => VerifyMultipartSwitchAndRecoveryAsync(scope)),
            ("close during multipart subtitle reconciliation", () => VerifyInterruptedEditionSwitchAsync(scope, splitSource: false, close: true)),
            ("failed single-to-split switch", () => VerifyInterruptedEditionSwitchAsync(scope, splitSource: false)),
            ("failed split-to-single switch", () => VerifyInterruptedEditionSwitchAsync(scope, splitSource: true)),
            ("outgoing stream failure during single-to-split switch", () => VerifyInterruptedEditionSwitchAsync(scope, splitSource: false, outgoingError: true)),
            ("outgoing stream failure during split-to-single switch", () => VerifyInterruptedEditionSwitchAsync(scope, splitSource: true, outgoingError: true)),
            ("missing multipart successor holds Next Up", () => VerifyMissingVideoPartAsync(scope)),
            ("multipart feature stays out of room and temporary starts", () => VerifyMultipartAuthorityExclusionsAsync(scope)),
            ("catalog and library grids reload the settled multipart row", () => VerifyMultipartGridProgressAsync(scope)),
            ("solo confirmation during room adoption", () => VerifySoloConfirmationOrderAsync(scope, SoloRace.Room)),
            ("primary play interrupted by lobby adoption", () => VerifySoloConfirmationOrderAsync(scope, SoloRace.PrimaryLobby)),
            ("shuffle interrupted by lobby adoption", () => VerifySoloConfirmationOrderAsync(scope, SoloRace.ShuffleLobby)),
            ("replacement shuffle interrupted by lobby adoption", () => VerifySoloConfirmationOrderAsync(scope, SoloRace.ReplaceShuffleLobby)),
            ("shuffle confirmation during autoplay", () => VerifySoloConfirmationOrderAsync(scope, SoloRace.ShuffleAutoplay)),
            ("shuffle confirmation during multipart EOF", () => VerifySoloConfirmationOrderAsync(scope, SoloRace.ShuffleVideoPart)),
            ("shuffle confirmation during shuffle advance", () => VerifySoloConfirmationOrderAsync(scope, SoloRace.ShuffleAdvance)),
            ("declined viewer play during shuffle advance", () => VerifyDeclinedPlayDuringAdvanceAsync(scope, PlaybackStartTrigger.Automatic)),
            ("declined viewer play during explicit shuffle advance", () => VerifyDeclinedPlayDuringAdvanceAsync(scope, PlaybackStartTrigger.Viewer)),
            ("replacement canceled during shuffle advance drain", () => VerifyCanceledDrainDuringAdvanceAsync(scope)),
            ("shuffle drain interrupted by canceled replacement", () => VerifyCanceledDrainDuringAdvanceAsync(scope, shuffleFirst: true)),
            ("lobby adopted during viewer advance", () => VerifyLobbyDuringAdvanceAsync(scope, upgraded: false)),
            ("upgraded lobby adopted during viewer advance", () => VerifyLobbyDuringAdvanceAsync(scope, upgraded: true)),
            ("Play Now recovers a committed pick after lobby adoption", () => VerifyLobbyDuringAdvanceAsync(scope, upgraded: true, playNow: true)),
            ("countdown during canceled queued play", () => VerifyQueuedPlayCountdownAsync(scope)),
            ("shuffle countdown during canceled queued play", () => VerifyQueuedPlayCountdownAsync(scope, shuffle: true)),
            ("failed shuffle countdown stays stopped", () => VerifyFailedShuffleCountdownAsync(scope)),
            ("autoplay re-enable after shuffle failure", () => VerifyFailedShuffleCountdownAsync(scope, ShuffleRecovery.Toggle)),
            ("pick another after shuffle failure", () => VerifyFailedShuffleCountdownAsync(scope, ShuffleRecovery.PickAnother)),
            ("replacement canceled during pick another", () => VerifyFailedShuffleCountdownAsync(scope, ShuffleRecovery.CanceledReplacement)),
            ("autoplay toggled during pick another", () => VerifyFailedShuffleCountdownAsync(scope, ShuffleRecovery.ToggleDuringSkip)),
            ("dismissed skip during another episode's EOF", () => VerifyDismissDuringSkipAsync(scope)),
            ("Play Now before autoplay loads", () => VerifyPlayNowRaceAsync(scope, early: false)),
            ("early Play Now across EOF and lobby adoption", () => VerifyPlayNowRaceAsync(scope, early: true)),
            ("lobby adopted during shuffle drain", () => VerifyShuffleDrainAsync(scope, playing: false)),
            ("playing room attached during shuffle drain", () => VerifyShuffleDrainAsync(scope, playing: true)),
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

    private static async Task VerifyMultipartTimelineAsync(LifecycleScope scope)
    {
        var wire = scope.Wire;
        var player = scope.Player;
        wire.MultipartTimeline = wire.AcceptStart = true;

        void SetFilePosition(double position)
        {
            typeof(PlayerService).GetMethod("CompleteMpvLoadBusy", Private)!.Invoke(player, [GetField(player, "_mpvLoadBusyRevision")]);
            SetField(player, "_transportHasFirstOutput", true);
            SetField(player, "_timelineOffsetSeconds", position);
        }

        async Task FinishAsync(double position, int expectedStops)
        {
            SetFilePosition(position);
            await player.CloseAsync();
            await Until(() => wire.MultipartStops.Count == expectedStops);
            Check(wire.MultipartStops[^1].GetProperty("position").GetDouble() == position, "Stop used the wrong file clock.");
        }

        await player.PlayAsync("multipart-video", fileId: 42, sourceVersionPinned: false);
        Check(wire.Starts[0].GetProperty("client_features").EnumerateArray().Any(value => value.GetString() == "multipart_item_timeline_v1") &&
            !wire.Starts[0].TryGetProperty("start_position", out _) && player.ActiveMediaFileId == 44 && player.RequestedMediaFileId == 44 &&
            player.Manager?.CurrentSession?.Position == 120 &&
            (double)typeof(PlayerService).GetProperty("CurrentMediaDuration", Private)!.GetValue(player)! == 900,
            "Resume failed to adopt the server's alternate-duration copy and part-local timeline.");
        await FinishAsync(130, 1);
        Check(wire.MultipartPosition == 1330 && !wire.MultipartPlayed, "A partial stop in part two lost the whole-item row.");

        await player.PlayAsync("multipart-video", fromStart: true, fileId: 43);
        Check(player.ActiveMediaFileId == 42 && wire.Starts[1].GetProperty("start_position").GetDouble() == 0,
            "Play from start failed to open the first part explicitly at zero.");
        await FinishAsync(40, 2);
        Check(wire.MultipartPosition == 40 && !wire.MultipartPlayed, "A partial stop in part one did not update the row.");

        await player.PlayAsync("multipart-video", fromStart: true, fileId: 42);
        SetFilePosition(1200);
        typeof(PlayerService).GetMethod("HandleMpvEndSignal", Private)!.Invoke(player, ["end-file"]);
        await Until(() => player.ActiveMediaFileId == 43 && wire.MultipartStops.Count == 3);
        Check(player.ContentId == "multipart-video" && wire.Starts[3].GetProperty("file_id").GetString() == "43" &&
            wire.Starts[3].GetProperty("start_position").GetDouble() == 0 &&
            wire.MultipartStops[2].GetProperty("position").GetDouble() == 1200 && !wire.MultipartPlayed,
            "Earlier EOF failed to advance the same item at zero or marked it watched.");
        await FinishAsync(70, 4);
        Check(wire.MultipartPlayed && wire.MultipartPosition == 0, "The last part did not complete the item.");

        wire.MultipartPosition = 1320;
        await player.PlayAsync("multipart-video", fileId: 43);
        Check(!wire.Starts[^1].TryGetProperty("start_position", out _) && player.ActiveMediaFileId == 44 &&
            player.Manager?.CurrentSession?.Position == 120,
            "A later filename without a position discarded the active rewatch bookmark.");
        scope.Auth.SelectProfile("replacement", profile: new() { Id = "replacement", Name = "Replacement fixture" });
        await player.CloseAsync();
        CheckNoPlaybackRequests(scope, "replacement", "Multipart stop used the successor profile.");
        Check(wire.MultipartStops.Count == 4, "Retired multipart authority sent a stop.");
    }

    private static async Task VerifyScopedMultipartAsync(LifecycleScope scope)
    {
        var wire = scope.Wire;
        var player = scope.Player;
        wire.MultipartTimeline = wire.AcceptStart = wire.ScopedMultipartInventory = true;

        await player.PlayAsync("multipart-video", fileId: 41, libraryId: 73, sourceVersionPinned: false);
        Check(wire.Watches.Any(uri => uri.Query.Contains("library_id=73", StringComparison.Ordinal)) &&
            wire.Watches.Any(uri => !uri.Query.Contains("library_id=", StringComparison.Ordinal)) &&
            player.ActiveLibraryId == 73 && player.ActiveMediaFileId == 44 &&
            player.Manager is { UsesMultipartTimeline: true, IsFinalMultipartPart: true } &&
            player.Versions.Any(version => version.FileId == 44 && version.Duration == 900),
            "A scoped resume could not load the server's alternate edition or lost its library navigation scope.");
        await player.CloseAsync();

        wire.MultipartPosition = 40;
        await player.PlayAsync("multipart-video", fileId: 41, libraryId: 73, sourceVersionPinned: false);
        Check(player.ActiveMediaFileId == 42 && player.Manager is { UsesMultipartTimeline: true, IsFinalMultipartPart: false },
            "The scoped resume did not adopt the first part of the effective edition.");
        typeof(PlayerService).GetMethod("CompleteMpvLoadBusy", Private)!.Invoke(player, [GetField(player, "_mpvLoadBusyRevision")]);
        SetField(player, "_transportHasFirstOutput", true);
        SetField(player, "_timelineOffsetSeconds", 1200d);
        typeof(PlayerService).GetMethod("HandleMpvEndSignal", Private)!.Invoke(player, ["end-file"]);
        await Until(() => player.ActiveMediaFileId == 43);
        Check(player.ActiveLibraryId == 73 && wire.Starts[^1].GetProperty("file_id").GetString() == "43" &&
            wire.Starts[^1].GetProperty("start_position").GetDouble() == 0 && !wire.MultipartPlayed,
            "The next part came from the original library or completed the item early.");
    }

    private static async Task VerifyMultipartSwitchAndRecoveryAsync(LifecycleScope scope)
    {
        var wire = scope.Wire;
        var player = scope.Player;
        wire.MultipartTimeline = wire.AcceptStart = true;

        void SetFilePosition(double position)
        {
            typeof(PlayerService).GetMethod("CompleteMpvLoadBusy", Private)!.Invoke(player, [GetField(player, "_mpvLoadBusyRevision")]);
            SetField(player, "_transportHasFirstOutput", true);
            SetField(player, "_timelineOffsetSeconds", position);
        }
        void CheckStart(int fileId, double position)
        {
            var start = wire.Starts[^1];
            Check(start.GetProperty("file_id").GetString() == fileId.ToString(System.Globalization.CultureInfo.InvariantCulture) &&
                start.GetProperty("start_position").GetDouble() == position &&
                start.GetProperty("client_features").EnumerateArray().Any(value => value.GetString() == "multipart_item_timeline_v1") &&
                player.ActiveMediaFileId == fileId, "Replacement did not start the expected file and position with the multipart feature.");
        }

        await player.PlayAsync("multipart-video", fileId: 45, startPositionOverride: 1320);
        CheckStart(45, 1320);
        Check(player.Versions.All(file => file.FileId != 44), "Test requires a nested-only copy absent from initial Versions.");

        SetFilePosition(1320);
        await player.SwitchVersionAsync(player.Versions.Single(file => file.FileId == 42));
        CheckStart(44, 120);
        Check(player.ActiveVersion is { FileId: 44, Duration: 900 }, "Edition switch did not adopt the nested-only copy.");

        SetFilePosition(121);
        var beforeReplan = player.Manager?.CurrentSession?.PlanId;
        var beforeLoad = GetField(player, "_playbackFileGeneration");
        await player.SelectQualityAsync("720p");
        Check(player.Manager?.CurrentSession?.PlanId != beforeReplan &&
            !Equals(GetField(player, "_playbackFileGeneration"), beforeLoad) &&
            player.ActiveVersion?.FileId == 44 && wire.MultipartReplans.Count == 1 &&
            wire.MultipartReplans[0].GetProperty("position_seconds").GetDouble() == 121 &&
            wire.MultipartReplans[0].GetProperty("client_features").EnumerateArray().Any(
                value => value.GetString() == "multipart_item_timeline_v1"),
            "A quality replan could not load the nested-only copy at its local position.");

        SetFilePosition(122);
        var expired = player.Manager?.CurrentSession;
        wire.MissingNextMultipartProgress = true;
        var recover = typeof(PlayerService).GetMethod("RecoverInterruptedStreamCoreAsync", Private)!;
        await (Task)recover.Invoke(player, [122d, "viewer-retry", expired, (Func<bool>)(() => true)])!;
        Check(!wire.MissingNextMultipartProgress && player.Manager?.CurrentSession?.SessionId != expired?.SessionId,
            "Recovery did not replace the expired multipart session.");
        CheckStart(44, 120);
    }

    private static async Task VerifyInterruptedEditionSwitchAsync(LifecycleScope scope, bool splitSource, bool close = false,
        bool outgoingError = false)
    {
        var wire = scope.Wire;
        var player = scope.Player;
        wire.MultipartTimeline = wire.AcceptStart = true;
        var source = splitSource ? 43 : 45;
        var position = splitSource ? 40d : 1320d;
        var target = splitSource ? 45 : 44;
        var mapped = splitSource ? 1240d : 120d;
        await player.PlayAsync("multipart-video", fileId: source, startPositionOverride: position);
        typeof(PlayerService).GetMethod("CompleteMpvLoadBusy", Private)!.Invoke(player, [GetField(player, "_mpvLoadBusyRevision")]);
        SetField(player, "_transportHasFirstOutput", true);
        SetField(player, "_timelineOffsetSeconds", position);
        player.Manager!.RecordExecutedSubtitleSelection(new() { Source = "embedded", Language = "eng", Codec = "subrip" }, source);
        var initialLoad = GetField(player, "_playbackFileGeneration");
        wire.HoldMultipartReplan = close || outgoingError;
        wire.FailMultipartReplan = !wire.HoldMultipartReplan;
        var switching = player.SwitchVersionAsync(player.Versions.Single(file => file.FileId == (splitSource ? 45 : 42)));
        if (wire.HoldMultipartReplan)
        {
            try
            {
                await wire.BoundaryStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Check(player.Manager?.CurrentSession?.Position == mapped && player.ActiveMediaFileId == target,
                    "Subtitle reconciliation did not hold the adopted part.");
                if (outgoingError)
                {
                    // The fixture's mpv is unwired; deliver DirectStreamError to its player handler.
                    var attempts = GetField(player, "_consecutiveFileLoadTimeouts");
                    typeof(PlayerService).GetMethod("HandleMpvFailure", Private)!.Invoke(player, ["outgoing input failed", true]);
                    Check(Equals(attempts, GetField(player, "_consecutiveFileLoadTimeouts")) &&
                        Equals(initialLoad, GetField(player, "_playbackFileGeneration")),
                        "The outgoing input consumed the replacement's load retry.");
                }
                else
                {
                    await player.CloseAsync().WaitAsync(TimeSpan.FromSeconds(5));
                    await Until(() => wire.MultipartStops.Count == 2);
                    Check(wire.MultipartStops.Any(stop => stop.GetProperty("position").GetDouble() == mapped) && !wire.MultipartPlayed,
                        "Close reported the outgoing clock to the newly adopted part.");
                }
            }
            finally { wire.ReleaseBoundary.TrySetResult(); }
            await switching;
            if (outgoingError)
                Check(!Equals(initialLoad, GetField(player, "_playbackFileGeneration")) && player.ActiveVersion?.FileId == target &&
                    Equals(GetField(player, "_transportStartPosition"), mapped),
                    "The replacement did not load at its mapped position after the outgoing input failed.");
            return;
        }

        await switching;
        await Until(() => wire.Starts.Count == 4 && !Equals(initialLoad, GetField(player, "_playbackFileGeneration")));
        var recovery = wire.Starts[^1];
        Check(wire.MultipartReplans[0].GetProperty("operation").GetString() == "track_change" &&
            recovery.GetProperty("file_id").GetString() == target.ToString(System.Globalization.CultureInfo.InvariantCulture) &&
            recovery.GetProperty("start_position").GetDouble() == mapped && player.ActiveMediaFileId == target,
            "Recovery did not use the adopted edition's file and local clock.");
    }

    private static async Task VerifyMissingVideoPartAsync(LifecycleScope scope)
    {
        var player = scope.Player;
        scope.Wire.MultipartTimeline = scope.Wire.AcceptStart = true;
        await player.PlayAsync("multipart-video", fileId: 42, startPositionOverride: 0);
        var detail = player.Manager!.WatchDetail!;
        detail.Type = "episode";
        detail.SeriesId = "series";
        detail.PlaybackVariants[0].Parts.RemoveAll(part => part.PartIndex == 2);
        typeof(PlayerService).GetMethod("CompleteMpvLoadBusy", Private)!.Invoke(player, [GetField(player, "_mpvLoadBusyRevision")]);
        SetField(player, "_transportHasFirstOutput", true);
        SetField(player, "_timelineOffsetSeconds", 1200d);
        SetField(player, "_nextUpPromptSeconds", 30);
        Check(!(bool)typeof(PlayerService).GetMethod("IsNextUpPromptDue", Private)!.Invoke(player, [1190d])!,
            "Next Up opened early for a scoped first part.");
        typeof(PlayerService).GetMethod("HandleMpvEndSignal", Private)!.Invoke(player, ["end-file"]);
        Check(!(bool)GetField(player, "_playingNextShown")! && player.ActiveMediaFileId == 42 && scope.Wire.Starts.Count == 1,
            "EOF skipped an unavailable part.");
    }

    private static async Task VerifyMultipartAuthorityExclusionsAsync(LifecycleScope scope)
    {
        var wire = scope.Wire;
        var player = scope.Player;
        wire.MultipartTimeline = wire.AcceptStart = true;
        void CheckStart()
        {
            var start = wire.Starts[^1];
            Check(start.GetProperty("file_id").GetString() == "43" && start.GetProperty("start_position").GetDouble() == 29 &&
                !start.GetProperty("client_features").EnumerateArray().Any(value => value.GetString() == "multipart_item_timeline_v1"),
                "A room or temporary playback start opted into the ordinary profile's multipart timeline.");
        }
        Check(!player.IsWatchTogetherPlayback, "Test requires a room request before room state is published.");
        await player.PlayAsync("multipart-video", fileId: 43, startPositionOverride: 29, roomPlayback: true);
        CheckStart();
        await player.CloseAsync();

        var temporary = new PlaybackAuthorityScope(scope.Client, scope.Auth);
        await player.PlayAsync("multipart-video", fileId: 43, startPositionOverride: 29, authority: temporary);
        Check(player.HasRemoteAuthority, "The temporary playback authority was not adopted.");
        CheckStart();
        await player.CloseAsync();

        await player.PlayAsync("fixture-extra", fileId: 42, startPositionOverride: 29);
        var extra = wire.Starts[^1];
        Check(extra.GetProperty("file_id").GetString() == "42" && extra.GetProperty("start_position").GetDouble() == 29 &&
            !extra.GetProperty("client_features").EnumerateArray().Any(value => value.GetString() == "multipart_item_timeline_v1"),
            "An extra opted into the multipart timeline.");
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
            Check(scope.Player.IsSwitchingContent, "Outgoing EOF is unguarded while the transport drain waits.");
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

    private static async Task VerifyMultipartGridProgressAsync(LifecycleScope scope)
    {
        var wire = scope.Wire;
        wire.MultipartGrid = true;

        async Task VerifyAsync(SiloPlayer.Core.Models.Home.MediaItem item, Action<PlaybackProgressUpdated> receive,
            Action<MediaSurfaceChanged> mutate, bool library)
        {
            var reads = wire.MultipartGridReads.Count;
            var save = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Check(item.PositionSeconds == 120 && item.DurationSeconds == 600, "The grid did not mount the initial item row.");
            receive(new(item.ContentId, 40, 200, false)
            {
                RefreshServerProgress = true, Identity = scope.Client.CaptureIdentityContext(), Persisted = save.Task,
            });
            try
            {
                await Task.Delay(80);
                Check(wire.MultipartGridReads.Count == reads && item.PositionSeconds == 120 && item.DurationSeconds == 600,
                    "The grid used the file sample or read the server before the save settled.");
            }
            finally { save.TrySetResult(); }
            await Until(() => item.PositionSeconds == 390);
            Check(item.DurationSeconds == 600 && item.UserState?.Played == true &&
                wire.MultipartGridReads.Count == reads + 1 && (!library || LibraryScoped(wire.MultipartGridReads[^1])),
                "The grid did not adopt the server row in its original library scope.");

            foreach (var watched in new[] { false, true })
            {
                var held = wire.HeldGridProgress = new(TaskCreationOptions.RunContinuationsAsynchronously);
                var before = wire.MultipartGridReads.Count;
                try
                {
                    receive(new(item.ContentId, 10, 200, false) { RefreshServerProgress = true });
                    await Until(() => wire.MultipartGridReads.Count > before);
                    mutate(new(watched ? MediaSurfaceChangeKind.WatchedMarked : MediaSurfaceChangeKind.WatchedCleared, item.ContentId));
                    await Until(() => item.UserState?.Played == watched);
                }
                finally
                {
                    held.TrySetResult(!watched);
                    wire.HeldGridProgress = null;
                }
                await Task.Delay(100);
                Check(item.UserState?.Played == watched && item.PositionSeconds == 390,
                    "A delayed multipart row undid the newer watched-state action.");
            }

            if (library)
            {
                var held = wire.HeldGridProgress = new(TaskCreationOptions.RunContinuationsAsynchronously);
                var before = wire.MultipartGridReads.Count;
                try
                {
                    receive(new(item.ContentId, 10, 200, false) { RefreshServerProgress = true });
                    await Until(() => wire.MultipartGridReads.Count > before);
                    mutate(new(MediaSurfaceChangeKind.FavoriteAdded, item.ContentId));
                    await Until(() => item.UserState?.IsFavorite == true);
                }
                finally
                {
                    held.TrySetResult(false);
                    wire.HeldGridProgress = null;
                }
                await Until(() => item.PositionSeconds == 210);
                Check(item.UserState is { IsFavorite: true, Played: false } && item.DurationSeconds == 600,
                    "Library did not keep both the favorite and the settled multipart progress.");
            }
        }

        scope.Frame.Navigate(typeof(CatalogPage), new CatalogNavigation("favorites", "Favorites"));
        var catalog = (CatalogPage)scope.Frame.Content;
        var items = (IList<SiloPlayer.Core.Models.Home.MediaItem>)GetField(catalog, "_items")!;
        await Until(() => items.Count == 1);
        await VerifyAsync(items[0], catalog.Receive, catalog.Receive, false);

        scope.Frame.Navigate(typeof(LibraryPage), new LibraryPage.NavigationArgs(
            new Library { Id = 73, Name = "Movies", Type = "movie" }, InitialTab: "Library"));
        var library = (LibraryPage)scope.Frame.Content;
        await Until(() => library.ViewModel.GetWindowItem(0) != null && !library.ViewModel.IsLoading);
        await VerifyAsync(library.ViewModel.GetWindowItem(0)!, library.Receive, library.Receive, true);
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
                Check(scope.Player.IsSwitchingContent,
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

    // The recent-party entry type is internal to the published application.
    private static Func<SiloApiClient, AuthService, Task<T?>> HoldFirstPartyRead<T>(TaskCompletionSource started, Task release) where T : class
    {
        var reads = 0;
        return async (_, _) =>
        {
            if (Interlocked.Increment(ref reads) == 1) { started.TrySetResult(); await release; }
            return null;
        };
    }

    private enum SoloRace { Viewer, Autoplay, VideoPart, Room, PrimaryLobby, ShuffleLobby, ReplaceShuffleLobby,
        ShuffleAutoplay, ShuffleVideoPart, ShuffleAdvance }

    private static async Task VerifySoloConfirmationOrderAsync(LifecycleScope scope, SoloRace race = SoloRace.Viewer)
    {
        scope.Wire.AcceptStart = true;
        if (race is SoloRace.ReplaceShuffleLobby or SoloRace.ShuffleAdvance)
        {
            await scope.Player.StartShuffleAsync(new("library", "73")).WaitAsync(TimeSpan.FromSeconds(3));
            Check(scope.Player.ActiveShuffle?.Id == "shuffle-73" && scope.Player.ContentId == "pick-73",
                "The original shuffle did not start with its server pick.");
        }
        else if (race == SoloRace.ShuffleLobby)
        {
            await scope.Player.PlayAsync("boxset-film").WaitAsync(TimeSpan.FromSeconds(3));
            Check(!scope.Player.IsShufflePlayback && scope.Player.ContentId == "boxset-film", "Expected ordinary movie playback.");
        }
        else if (race is SoloRace.Autoplay or SoloRace.ShuffleAutoplay)
        {
            await scope.Player.PlayAsync("current-episode").WaitAsync(TimeSpan.FromSeconds(3));
            SetField(scope.Player, "_nextUpPromptSeconds", 15);
            scope.Player.WatchDetail!.SeriesId = "fixture-series";
            scope.Player.SetNextEpisodeHint("current-episode", "next-episode", null, null, null, null, runtimeSeconds: 1200);
            Check(scope.Player.HasNextEpisodeForCurrentPlayback, "The current episode has no autoplay target.");
        }
        else if (race is SoloRace.VideoPart or SoloRace.ShuffleVideoPart)
        {
            await scope.Player.PlayAsync("multipart-video", fileId: 42, libraryId: 73).WaitAsync(TimeSpan.FromSeconds(3));
            Check(scope.Player.ActiveMediaFileId == 42 && PlaybackPartSequence.NextFileId(scope.Player.WatchDetail, 42) == 43,
                "The first video part has no continuation.");
            // The synthetic mpv input never opens. Complete its busy claim and put the source clock at EOF.
            typeof(PlayerService).GetMethod("CompleteMpvLoadBusy", Private)!.Invoke(scope.Player, [GetField(scope.Player, "_mpvLoadBusyRevision")]);
            SetField(scope.Player, "_timelineOffsetSeconds", 1200d);
        }
        var coordinator = scope.Services.GetRequiredService<WatchTogetherCoordinator>();
        var lookup = typeof(WatchTogetherCoordinator).GetProperty("ReadRecentPartyAsync", Private)!;
        var original = lookup.GetValue(coordinator);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entry = lookup.PropertyType.GenericTypeArguments[^1].GenericTypeArguments.Single();
        var held = typeof(EpisodeQuickPlayNativeFixture).GetMethod(nameof(HoldFirstPartyRead), BindingFlags.NonPublic | BindingFlags.Static)!
            .MakeGenericMethod(entry).Invoke(null, [started, release.Task]);
        lookup.SetValue(coordinator, held);
        try
        {
            var originalShuffle = scope.Player.ActiveShuffle;
            var originalContent = scope.Player.ContentId;
            var originalSession = scope.Player.Manager?.CurrentSession;
            var first = race switch
            {
                SoloRace.ShuffleLobby or SoloRace.ReplaceShuffleLobby or SoloRace.ShuffleAutoplay or SoloRace.ShuffleVideoPart or
                    SoloRace.ShuffleAdvance => scope.Player.StartShuffleAsync(new("library", "74")),
                SoloRace.PrimaryLobby => scope.Player.PlayPrimaryAsync("boxset-film", 73, scope.Client.CaptureContext(),
                    scope.Client.CaptureIdentityContext(), CancellationToken.None),
                _ => scope.Player.PlayAsync("slow-confirmation"),
            };
            await started.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Check(!first.IsCompleted, "The first request did not wait for recent parties.");
            if (race is SoloRace.PrimaryLobby or SoloRace.ShuffleLobby or SoloRace.ReplaceShuffleLobby)
            {
                var lobby = new WatchTogetherRoomViewModel(scope.Playback, scope.Client)
                {
                    RoomId = "fixture-lobby", RoomToken = "synthetic-lobby", ConnectionState = "connected",
                    Room = new() { RoomId = "fixture-lobby", Phase = "lobby" },
                };
                Check(ReferenceEquals(originalShuffle, scope.Player.ActiveShuffle) && scope.Player.ActiveShuffleId == originalShuffle?.Id,
                    "A pending shuffle changed the outgoing title's post-roll before confirmation.");
                coordinator.SetActiveRoom(lobby);
                release.TrySetResult();
                if (race == SoloRace.PrimaryLobby)
                {
                    var reported = false;
                    try { await first.WaitAsync(TimeSpan.FromSeconds(3)); }
                    catch (InvalidOperationException ex) when (ex.Message.Contains("open the current Watch Party")) { reported = true; }
                    Check(reported && scope.Wire.Watches.Count == 0 && scope.Wire.Starts.Count == 0,
                        "A rejected primary Play did not report abandonment before loading.");
                }
                else
                {
                    await first.WaitAsync(TimeSpan.FromSeconds(3));
                    Check(originalSession != null && ReferenceEquals(originalSession, scope.Player.Manager?.CurrentSession) &&
                        scope.Player.ContentId == originalContent && ReferenceEquals(originalShuffle, scope.Player.ActiveShuffle) &&
                        scope.Player.ActiveShuffleId == originalShuffle?.Id && scope.Wire.Watches.Count == 1 && scope.Wire.Starts.Count == 1,
                        "A rejected shuffle changed the playing title or its shuffle snapshot.");
                    // Confirmation now precedes the POST. No server shuffle should exist to discard.
                    Check(scope.Wire.Requests.Count(r => r.Path == "/api/v2/shuffles") == (originalShuffle == null ? 0 : 1) &&
                        scope.Wire.DeletedShuffles.Count == 0, "A rejected confirmation created or deleted a shuffle.");
                }
                Check(ReferenceEquals(coordinator.ActiveRoom, lobby) && scope.Wire.Stops == 0, "Solo playback displaced the lobby or stopped playback.");
                return;
            }
            if (race is SoloRace.Autoplay or SoloRace.VideoPart or SoloRace.ShuffleAutoplay or SoloRace.ShuffleVideoPart or SoloRace.ShuffleAdvance)
            {
                if (race is SoloRace.VideoPart or SoloRace.ShuffleVideoPart)
                {
                    typeof(PlayerService).GetMethod("HandleMpvEndSignal", Private)!.Invoke(scope.Player, ["end-file"]);
                    await Until(() => scope.Player.ActiveMediaFileId == 43 && GetField(scope.Player, "_playRequestCts") == null);
                    Check(!first.IsCompleted && scope.Player.ContentId == "multipart-video" && scope.Player.ActiveLibraryId == 73 &&
                        scope.Wire.Starts[1].GetProperty("file_id").GetString() == "43" && LibraryScoped(scope.Wire.Watches[1]),
                        "EOF did not advance to the next file in the same library while confirmation was pending.");
                }
                else
                {
                    await scope.Player.ContinuePlayingNextAsync(PlaybackStartTrigger.Automatic).WaitAsync(TimeSpan.FromSeconds(3));
                    Check(!first.IsCompleted && scope.Player.ContentId == (race == SoloRace.ShuffleAdvance ? "next-73" : "next-episode") &&
                        scope.Player.Manager?.CurrentSession != null,
                        "Autoplay did not advance while the viewer selection awaited confirmation.");
                }
                release.TrySetResult();
                await first.WaitAsync(TimeSpan.FromSeconds(3));
                var shuffle = race is SoloRace.ShuffleAutoplay or SoloRace.ShuffleVideoPart or SoloRace.ShuffleAdvance;
                Check(scope.Player.ContentId == (shuffle ? "pick-74" : "slow-confirmation") && scope.Player.Manager?.CurrentSession != null && scope.Wire.Starts.Count == 3,
                    "Automatic continuation discarded the confirmed viewer selection.");
                if (shuffle)
                    Check(scope.Player.ActiveShuffle?.Id == "shuffle-74" && scope.Player.ActiveLibraryId == 74 &&
                        scope.Player.ShuffleNext?.ContentId == "next-74", "The confirmed shuffle lost its server pick or scope.");
                return;
            }
            Check(scope.Wire.Watches.Count == 0, "The pending selection started a watch read before confirmation.");
            if (race == SoloRace.Room)
            {
                var room = new WatchTogetherRoomViewModel(scope.Playback, scope.Client)
                {
                    RoomId = "fixture-room", RoomToken = "synthetic-room", ConnectionState = "connected",
                    Room = new() { RoomId = "fixture-room", Phase = "playing", PlaybackState = "paused",
                        SelectedContentId = "room-a", SelectionRevision = 4 },
                };
                coordinator.SetActiveRoom(room);
                await Until(() => room.AttachedSessionId != null && GetField(scope.Player, "_playRequestCts") == null);
                var session = scope.Player.Manager?.CurrentSession;
                Check(!first.IsCompleted && session != null && room.AttachedSessionId == session.SessionId,
                    "The room did not attach while solo confirmation was pending.");
                release.TrySetResult();
                await first.WaitAsync(TimeSpan.FromSeconds(3));
                Check(ReferenceEquals(coordinator.ActiveRoom, room) && scope.Player.IsWatchTogetherPlayback &&
                    ReferenceEquals(session, scope.Player.Manager?.CurrentSession) && scope.Player.ContentId == "room-a" &&
                    scope.Wire.Watches.Count == 1 && scope.Wire.Starts.Count == 1 && scope.Wire.Stops == 0,
                    "A stale solo confirmation replaced the newly adopted room session.");
                return;
            }
            await scope.Player.PlayAsync("new-selection").WaitAsync(TimeSpan.FromSeconds(3));
            var selected = scope.Player.Manager?.CurrentSession;
            release.TrySetResult();
            await first.WaitAsync(TimeSpan.FromSeconds(3));
            Check(selected != null && ReferenceEquals(selected, scope.Player.Manager?.CurrentSession) &&
                scope.Player.ContentId == "new-selection" && scope.Wire.Starts.Count == 1 && scope.Wire.Stops == 0,
                "A delayed solo confirmation replaced the newer selection.");
        }
        finally
        {
            lookup.SetValue(coordinator, original);
            release.TrySetResult();
        }
    }

    private static async Task VerifyDeclinedPlayDuringAdvanceAsync(LifecycleScope scope, PlaybackStartTrigger trigger)
    {
        scope.Wire.AcceptStart = true;
        await scope.Player.StartShuffleAsync(new("library", "73"));
        scope.Wire.HoldAdvance = true;
        var advance = scope.Player.ContinuePlayingNextAsync(trigger);
        var confirm = typeof(PlayerService).GetProperty("ConfirmSoloPlayback", Private)!;
        var original = confirm.GetValue(scope.Player);
        var decision = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Func<bool>? current = null;
        Task<bool> Hold(CancellationToken ct, Func<bool> ownsPrompt) { current = ownsPrompt; return decision.Task; }
        try
        {
            await scope.Wire.BoundaryStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
            confirm.SetValue(scope.Player, (Func<CancellationToken, Func<bool>, Task<bool>>)Hold);
            var viewer = scope.Player.PlayAsync("declined-selection");
            Check(current?.Invoke() == true && !viewer.IsCompleted, "The later viewer confirmation was not held.");
            scope.Wire.ReleaseBoundary.TrySetResult();
            await advance.WaitAsync(TimeSpan.FromSeconds(3));
            Check(current?.Invoke() == true, "The committed pick superseded the viewer prompt.");
            decision.TrySetResult(false);
            await viewer.WaitAsync(TimeSpan.FromSeconds(3));
            lock (scope.Wire.Requests)
                Check(scope.Wire.Requests.Count(r => r.Path == "/api/v2/shuffles/shuffle-73/advance") == 1,
                    "The committed shuffle pick required a second advance.");
            Check(scope.Player.ContentId == "next-73" && scope.Player.ActiveShuffle?.Current.ContentId == scope.Player.ContentId &&
                scope.Player.ShuffleNext?.ContentId == "later-73" && scope.Player.Manager?.CurrentSession != null &&
                scope.Wire.Starts.Count == 2,
                "Declining the viewer selection discarded or repeated the committed shuffle pick.");
        }
        finally
        {
            confirm.SetValue(scope.Player, original);
            decision.TrySetResult(false);
            scope.Wire.ReleaseBoundary.TrySetResult();
        }
    }

    private static async Task VerifyLobbyDuringAdvanceAsync(LifecycleScope scope, bool upgraded, bool playNow = false)
    {
        scope.Wire.AcceptStart = true;
        await scope.Player.StartShuffleAsync(new("library", "73"));
        var manager = scope.Player.Manager;
        var coordinator = scope.Services.GetRequiredService<WatchTogetherCoordinator>();
        var lobby = new WatchTogetherRoomViewModel(scope.Playback, scope.Client)
        {
            RoomId = "advance-lobby", ConnectionState = "connected",
            Room = new() { RoomId = "advance-lobby", Phase = "lobby" },
        };
        lobby.Capabilities.PartyUpgrades = upgraded;
        scope.Wire.HoldAdvance = true;
        var root = (FrameworkElement)scope.Window.Content;
        var card = (FrameworkElement)root.FindName("PlayingNextOverlay");
        void PlayNow() => typeof(MainWindow).GetMethod("PlayingNextPlayNow_Click", Private)!.Invoke(scope.Window, [card, null]);
        if (playNow)
        {
            SetField(scope.Player, "_nextUpPromptSeconds", 15);
            ShowEndedCountdown(scope, card);
            PlayNow();
            Check(card.Visibility == Visibility.Collapsed, "Play Now did not dismiss the countdown.");
        }
        var advance = playNow ? null : scope.Player.ContinuePlayingNextAsync(PlaybackStartTrigger.Viewer);
        try
        {
            await scope.Wire.BoundaryStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
            coordinator.SetActiveRoom(lobby);
            Check(!scope.Player.IsWatchTogetherPlayback, "A lobby should not own playback yet.");
        }
        finally { scope.Wire.ReleaseBoundary.TrySetResult(); }
        if (advance != null)
            Check(await advance.WaitAsync(TimeSpan.FromSeconds(3)) == PlayerService.PlayingNextResult.Withheld,
                "The newly adopted lobby did not withhold the viewer advance.");
        else await Until(() => card.Visibility == Visibility.Visible);
        Check(ReferenceEquals(coordinator.ActiveRoom, lobby) &&
            ReferenceEquals(manager, scope.Player.Manager) && scope.Player.ContentId == "pick-73" &&
            scope.Player.ActiveShuffle?.Current.ContentId == "next-73" && scope.Wire.Starts.Count == 1 && scope.Wire.Stops == 0,
            "A viewer advance used an earlier solo confirmation to displace a newly adopted lobby.");
        if (playNow)
        {
            Check(((TextBlock)root.FindName("PlayingNextTitleText")).Text == "Committed pick" &&
                ((Control)root.FindName("PlayingNextPlayNowButton")).IsEnabled && ((Control)root.FindName("PlayingNextStopShuffle")).IsEnabled &&
                !((Control)root.FindName("PlayingNextPickAnother")).IsEnabled && GetField(scope.Window, "_playingNextTimer") == null,
                "The withheld card did not offer Play Now and Stop for the committed pick.");
            var confirm = typeof(PlayerService).GetProperty("ConfirmSoloPlayback", Private)!;
            var original = confirm.GetValue(scope.Player);
            var confirmations = 0;
            Task<bool> Confirm(CancellationToken ct, Func<bool> current)
            {
                if (!current() || !ReferenceEquals(coordinator.ActiveRoom, lobby)) return Task.FromResult(false);
                ++confirmations;
                coordinator.ClearActiveRoom();
                return Task.FromResult(true);
            }
            confirm.SetValue(scope.Player, (Func<CancellationToken, Func<bool>, Task<bool>>)Confirm);
            try
            {
                PlayNow();
                await Until(() => scope.Player.ContentId == "next-73" && GetField(scope.Player, "_playRequestCts") == null);
                Check(confirmations == 1 && card.Visibility == Visibility.Collapsed && scope.Wire.Starts.Count == 2 &&
                    scope.Player.ShuffleNext?.ContentId == "later-73", "Play Now did not reconfirm and start the committed pick exactly once.");
            }
            finally { confirm.SetValue(scope.Player, original); }
        }
        lock (scope.Wire.Requests)
            Check(scope.Wire.Requests.Count(r => r.Path == "/api/v2/shuffles/shuffle-73/advance") == 1,
                "Adopting the lobby repeated the shuffle mutation.");
    }

    private static async Task VerifyCanceledDrainDuringAdvanceAsync(LifecycleScope scope, bool shuffleFirst = false)
    {
        scope.Wire.AcceptStart = true;
        await scope.Player.StartShuffleAsync(new("library", "73"));
        var manager = scope.Player.Manager;
        scope.Wire.HoldAdvance = true;
        var advance = scope.Player.ContinuePlayingNextAsync(PlaybackStartTrigger.Automatic);
        await scope.Wire.BoundaryStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
        var gate = (SemaphoreSlim)GetField(scope.Player, "_transportRestartGate")!;
        using var lifetime = new CancellationTokenSource();
        await gate.WaitAsync();
        try
        {
            if (shuffleFirst)
            {
                scope.Wire.ReleaseBoundary.TrySetResult();
                await Until(() => (bool)GetField(scope.Player, "_playDrainPending")!);
            }
            var priorRequest = GetField(scope.Player, "_playRequestCts");
            var viewer = scope.Player.PlayAsync("replacement", cancellationToken: lifetime.Token,
                expectedIdentityContext: scope.Client.CaptureIdentityContext());
            await Until(() => (bool)GetField(scope.Player, "_playDrainPending")! &&
                GetField(scope.Player, "_playRequestCts") is { } request && !ReferenceEquals(request, priorRequest));
            scope.Wire.ReleaseBoundary.TrySetResult();
            await Until(() => scope.Player.ActiveShuffle?.Current.ContentId == "next-73");
            Check(!advance.IsCompleted && !viewer.IsCompleted && ReferenceEquals(manager, scope.Player.Manager) &&
                scope.Player.ContentId == "pick-73", "The committed pick did not wait for the draining replacement.");
            lifetime.Cancel();
            await viewer.WaitAsync(TimeSpan.FromSeconds(3));
        }
        finally { lifetime.Cancel(); gate.Release(); scope.Wire.ReleaseBoundary.TrySetResult(); }
        var result = await advance.WaitAsync(TimeSpan.FromSeconds(3));
        Check(result == PlayerService.PlayingNextResult.Admitted && scope.Player.ContentId == "next-73" &&
            scope.Player.ActiveShuffle?.Current.ContentId == scope.Player.ContentId &&
            scope.Player.ShuffleNext?.ContentId == "later-73" && scope.Wire.Starts.Count == 2,
            "Canceling the transport drain lost the committed pick.");
        lock (scope.Wire.Requests)
            Check(scope.Wire.Requests.Count(r => r.Path == "/api/v2/shuffles/shuffle-73/advance") == 1,
                "Canceling the transport drain repeated the shuffle mutation.");
    }

    private static object ExpireCountdown(LifecycleScope scope)
    {
        SetField(scope.Window, "_playingNextRemaining", 1);
        var timer = GetField(scope.Window, "_playingNextTimer") ?? throw new InvalidOperationException("The ended card has no countdown to expire.");
        typeof(MainWindow).GetMethod("PlayingNextTimer_Tick", Private)!.Invoke(scope.Window, [timer, EventArgs.Empty]);
        return timer;
    }

    private static void ShowEndedCountdown(LifecycleScope scope, FrameworkElement card)
    {
        var generation = (long)GetField(scope.Window, "_playingNextPresentationGeneration")!;
        SetField(scope.Window, "_playingNextPresentationGeneration", generation + 1);
        SetField(scope.Player, "_postRollActive", true);
        SetField(scope.Player, "_postRollVideoEnded", true);
        SetField(scope.Window, "_playingNextAutoPlayLoaded", true);
        SetField(scope.Window, "_playingNextAutoPlay", true);
        card.Visibility = Visibility.Visible;
        typeof(MainWindow).GetMethod("StartPlayingNextCountdown", Private)!.Invoke(scope.Window, null);
    }

    private static object ShowAndExpireCountdown(LifecycleScope scope, FrameworkElement card)
    {
        ShowEndedCountdown(scope, card);
        return ExpireCountdown(scope);
    }

    private static async Task VerifyQueuedPlayCountdownAsync(LifecycleScope scope, bool shuffle = false)
    {
        scope.Wire.AcceptStart = true;
        if (shuffle) await scope.Player.StartShuffleAsync(new("library", "73"));
        else await scope.Player.PlayAsync("current-episode");
        SetField(scope.Player, "_nextUpPromptSeconds", 15);
        if (!shuffle)
        {
            scope.Player.WatchDetail!.SeriesId = "fixture-series";
            scope.Player.SetNextEpisodeHint("current-episode", "next-episode", null, null, null, null, runtimeSeconds: 1200);
        }
        var watching = (StillWatchingSession)GetField(scope.Player, "_stillWatching")!;
        var gate = (SemaphoreSlim)GetField(scope.Player, "_authoritySwitchGate")!;
        var card = (FrameworkElement)((FrameworkElement)scope.Window.Content).FindName("PlayingNextOverlay");
        using var lifetime = new CancellationTokenSource();
        await gate.WaitAsync();
        var viewer = scope.Player.PlayAsync("queued-selection", cancellationToken: lifetime.Token,
            expectedIdentityContext: scope.Client.CaptureIdentityContext());
        try
        {
            await Until(() => GetField(scope.Player, "_scopedViewerPlayCts") != null);
            Check(scope.Player.CanAdvanceAutomatically, "The outgoing countdown was already gated.");
            var timer = ShowAndExpireCountdown(scope, card);
            Check(card.Visibility == Visibility.Visible && GetField(scope.Window, "_playingNextTimer") is { } retry &&
                !ReferenceEquals(timer, retry), "A refused countdown did not rearm the surviving episode's card.");
        }
        finally
        {
            lifetime.Cancel();
            gate.Release();
            await viewer.WaitAsync(TimeSpan.FromSeconds(3));
        }
        try
        {
            Check(scope.Player.ContentId == (shuffle ? "pick-73" : "current-episode") && watching.AutomaticStarts == 0 && !watching.IsGated(1) &&
                GetField(watching, "_expectedAutomaticContentId") == null && scope.Player.CanAdvanceAutomatically,
                "A refused countdown counted or retained its still-watching claim.");
            ExpireCountdown(scope);
            var expected = shuffle ? "next-73" : "next-episode";
            await Until(() => scope.Player.ContentId == expected && GetField(scope.Player, "_playRequestCts") == null);
            Check(scope.Player.ContentId == expected && watching.AutomaticStarts == 1 && scope.Wire.Starts.Count == 2,
                "The surviving episode could not advance once at its next boundary.");
            if (shuffle)
                lock (scope.Wire.Requests)
                    Check(scope.Wire.Requests.Count(r => r.Path == "/api/v2/shuffles/shuffle-73/advance") == 1,
                        "The resumed shuffle countdown must advance exactly once.");
        }
        finally
        {
            typeof(MainWindow).GetMethod("StopPlayingNextCountdown", Private)!.Invoke(scope.Window, null);
            card.Visibility = Visibility.Collapsed;
        }
    }

    private enum ShuffleRecovery { PlayNow, Toggle, PickAnother, CanceledReplacement, ToggleDuringSkip }

    private static async Task VerifyFailedShuffleCountdownAsync(LifecycleScope scope, ShuffleRecovery recovery = ShuffleRecovery.PlayNow)
    {
        scope.Wire.AcceptStart = scope.Wire.FailAdvance = true;
        await scope.Player.StartShuffleAsync(new("library", "73"));
        SetField(scope.Player, "_nextUpPromptSeconds", 15);
        var card = (FrameworkElement)((FrameworkElement)scope.Window.Content).FindName("PlayingNextOverlay");
        var failures = 0;
        void Failed(string _) => ++failures;
        scope.Player.ShuffleFailed += Failed;
        try
        {
            ShowAndExpireCountdown(scope, card);
            await Until(() => failures != 0 && card.Visibility == Visibility.Visible);
            var drained = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            scope.Window.DispatcherQueue.TryEnqueue(() => drained.TrySetResult());
            await drained.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Check(failures == 1 && scope.Player.CanAdvanceAutomatically && scope.Player.ShuffleNext?.ContentId == "next-73" &&
                GetField(scope.Window, "_playingNextTimer") == null && card.Visibility == Visibility.Visible,
                "A still-watching callback rearmed a failed shuffle mutation.");
            typeof(MainWindow).GetMethod("ApplyPlayingNextAutoPlay", Private)!.Invoke(scope.Window, [true]);
            Check(GetField(scope.Window, "_playingNextTimer") == null, "A passive settings update retried a failed shuffle.");
            lock (scope.Wire.Requests)
                Check(scope.Wire.Requests.Count(r => r.Path == "/api/v2/shuffles/shuffle-73/advance") == 1,
                    "The failed shuffle retried without viewer input.");
            scope.Wire.FailAdvance = false;
            if (recovery != ShuffleRecovery.PlayNow)
            {
                scope.Wire.HoldSkip = recovery is ShuffleRecovery.CanceledReplacement or ShuffleRecovery.ToggleDuringSkip;
                if (recovery != ShuffleRecovery.Toggle)
                    typeof(MainWindow).GetMethod("PlayingNextPickAnother_Click", Private)!.Invoke(scope.Window, [card, null]);
                if (scope.Wire.HoldSkip) await scope.Wire.BoundaryStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
                if (recovery == ShuffleRecovery.CanceledReplacement)
                {
                    var manager = scope.Player.Manager;
                    var gate = (SemaphoreSlim)GetField(scope.Player, "_transportRestartGate")!;
                    using var lifetime = new CancellationTokenSource();
                    await gate.WaitAsync();
                    try
                    {
                        var viewer = scope.Player.PlayAsync("replacement", cancellationToken: lifetime.Token,
                            expectedIdentityContext: scope.Client.CaptureIdentityContext());
                        await Until(() => (bool)GetField(scope.Player, "_playDrainPending")!);
                        lifetime.Cancel();
                        await viewer.WaitAsync(TimeSpan.FromSeconds(3));
                        Check(ReferenceEquals(manager, scope.Player.Manager) && card.Visibility == Visibility.Visible,
                            "The canceled replacement took the outgoing shuffle.");
                    }
                    finally { lifetime.Cancel(); gate.Release(); }
                }
                if (recovery is ShuffleRecovery.Toggle or ShuffleRecovery.ToggleDuringSkip)
                {
                    var toggle = typeof(MainWindow).GetMethod("PlayingNextAutoplayToggle_Click", Private)!;
                    toggle.Invoke(scope.Window, [card, null]);
                    Check(GetField(scope.Window, "_playingNextAutoPlay") is false && GetField(scope.Window, "_playingNextTimer") == null,
                        "Turning autoplay off rearmed the countdown.");
                    toggle.Invoke(scope.Window, [card, null]);
                }
                if (recovery == ShuffleRecovery.ToggleDuringSkip)
                {
                    typeof(MainWindow).GetMethod("ApplyPlayingNextAutoPlay", Private)!.Invoke(scope.Window, [true]);
                    Check(GetField(scope.Window, "_playingNextTimer") == null, "Autoplay restarted while a skip was pending.");
                    // Even a timer already queued for the old pick must recheck eligibility.
                    typeof(MainWindow).GetMethod("StartPlayingNextCountdown", Private)!.Invoke(scope.Window, null);
                    ExpireCountdown(scope);
                    lock (scope.Wire.Requests)
                        Check(scope.Wire.Requests.Count(r => r.Path == "/api/v2/shuffles/shuffle-73/advance") == 1,
                            "The countdown advanced the old pick before the skip completed.");
                }
                if (scope.Wire.HoldSkip) scope.Wire.ReleaseBoundary.TrySetResult();
                await Until(() => GetField(scope.Window, "_playingNextTimer") != null);
                var expected = recovery == ShuffleRecovery.Toggle ? "next-73" : "alternate-73";
                Check(scope.Player.ShuffleNext?.ContentId == expected && card.Visibility == Visibility.Visible && failures == 1,
                    "Viewer intervention did not restart the countdown for the requested pick.");
                ExpireCountdown(scope);
                await Until(() => scope.Player.ContentId == expected && GetField(scope.Player, "_playRequestCts") == null);
                Check(scope.Wire.Starts.Count == 2, "The recovered countdown did not start exactly one successor.");
                return;
            }
            await scope.Player.ContinuePlayingNextAsync(PlaybackStartTrigger.Viewer).WaitAsync(TimeSpan.FromSeconds(3));
            Check(scope.Player.ContentId == "next-73" && scope.Wire.Starts.Count == 2, "An explicit retry was blocked.");
        }
        finally
        {
            scope.Player.ShuffleFailed -= Failed;
            scope.Wire.ReleaseBoundary.TrySetResult();
            scope.Wire.HoldSkip = scope.Wire.FailAdvance = false;
            typeof(MainWindow).GetMethod("StopPlayingNextCountdown", Private)!.Invoke(scope.Window, null);
            card.Visibility = Visibility.Collapsed;
        }
    }

    private static async Task VerifyDismissDuringSkipAsync(LifecycleScope scope)
    {
        scope.Wire.AcceptStart = true;
        await scope.Player.StartShuffleAsync(new("library", "73"));
        var card = (FrameworkElement)((FrameworkElement)scope.Window.Content).FindName("PlayingNextOverlay");
        scope.Wire.HoldSkip = true;
        try
        {
            ShowEndedCountdown(scope, card);
            typeof(MainWindow).GetMethod("PlayingNextPickAnother_Click", Private)!.Invoke(scope.Window, [card, null]);
            await scope.Wire.BoundaryStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
            typeof(MainWindow).GetMethod("DismissPlayingNext", Private)!.Invoke(scope.Window, null);
            await Until(() => scope.Player.State == PlayerState.Idle && GetField(scope.Player, "_closing") is false);

            await scope.Player.PlayAsync("current-episode");
            scope.Player.WatchDetail!.SeriesId = "fixture-series";
            scope.Player.SetNextEpisodeHint("current-episode", "next-episode", null, null, null, null, runtimeSeconds: 1200);
            SetField(scope.Player, "_nextUpPromptSeconds", 15);
            SetField(scope.Player, "_postRollActive", true);
            SetField(scope.Player, "_postRollVideoEnded", true);
            typeof(MainWindow).GetMethod("OnShowPlayingNextRequested", Private)!.Invoke(scope.Window, [true]);
            await Until(() => GetField(scope.Window, "_playingNextTimer") != null);
            var timer = GetField(scope.Window, "_playingNextTimer");
            scope.Wire.ReleaseBoundary.TrySetResult();
            await Until(() => GetField(scope.Window, "_pendingShuffleAction") == null);
            Check(ReferenceEquals(timer, GetField(scope.Window, "_playingNextTimer")), "Late skip changed the new episode's countdown.");
            ExpireCountdown(scope);
            await Until(() => scope.Player.ContentId == "next-episode" && GetField(scope.Player, "_playRequestCts") == null);
        }
        finally
        {
            scope.Wire.ReleaseBoundary.TrySetResult(); scope.Wire.HoldSkip = false;
            typeof(MainWindow).GetMethod("StopPlayingNextCountdown", Private)!.Invoke(scope.Window, null);
            card.Visibility = Visibility.Collapsed;
        }
    }

    private static async Task VerifyPlayNowRaceAsync(LifecycleScope scope, bool early)
    {
        scope.Wire.AcceptStart = true;
        await scope.Player.StartShuffleAsync(new("library", "73"));
        typeof(PlayerService).GetMethod("CompleteMpvLoadBusy", Private)!.Invoke(scope.Player, [GetField(scope.Player, "_mpvLoadBusyRevision")]);
        SetField(scope.Player, "_nextUpPromptSeconds", 15);
        SetField(scope.Player, "_postRollActive", true);
        SetField(scope.Player, "_postRollVideoEnded", !early);
        var root = (FrameworkElement)scope.Window.Content;
        var card = (FrameworkElement)root.FindName("PlayingNextOverlay");
        var play = (Control)root.FindName("PlayingNextPlayNowButton");
        var coordinator = scope.Services.GetRequiredService<WatchTogetherCoordinator>();
        var failures = 0;
        void Failed(string _) => ++failures;
        scope.Player.ShuffleFailed += Failed;
        scope.Wire.HoldAutoPlay = !early;
        scope.Wire.HoldAdvance = early;
        scope.Wire.FailAdvance = true;
        try
        {
            card.Visibility = Visibility.Visible;
            SetField(scope.Window, "_playingNextAutoPlayLoaded", false);
            var setting = (Task)typeof(MainWindow).GetMethod("RefreshPlayingNextAutoPlayAsync", Private)!.Invoke(scope.Window,
                [GetField(scope.Window, "_playingNextPresentationGeneration")])!;
            if (early) await setting;
            else await scope.Wire.BoundaryStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
            typeof(MainWindow).GetMethod("PlayingNextPlayNow_Click", Private)!.Invoke(scope.Window, [card, null]);
            if (early)
            {
                await scope.Wire.BoundaryStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
                SetField(scope.Player, "_postRollVideoEnded", true);
                typeof(MainWindow).GetMethod("OnShowPlayingNextRequested", Private)!.Invoke(scope.Window, [true]);
                await Until(() => card.Visibility == Visibility.Visible);
                var lobby = new WatchTogetherRoomViewModel(scope.Playback, scope.Client)
                {
                    RoomId = "advance-lobby", ConnectionState = "connected", Room = new() { RoomId = "advance-lobby", Phase = "lobby" },
                };
                lobby.Capabilities.PartyUpgrades = true;
                coordinator.SetActiveRoom(lobby);
                Check(!play.IsEnabled && GetField(scope.Window, "_playingNextTimer") == null, "EOF armed a competing shuffle advance.");
                typeof(MainWindow).GetMethod("StartPlayingNextCountdown", Private)!.Invoke(scope.Window, null);
                ExpireCountdown(scope);
                scope.Wire.ReleaseBoundary.TrySetResult();
            }
            await Until(() => failures != 0 && card.Visibility == Visibility.Visible && play.IsEnabled);
            Check(GetField(scope.Window, "_playingNextTimer") == null, "Play Now failure retried without a viewer decision.");
            if (early)
            {
                typeof(MainWindow).GetMethod("ApplyPlayingNextAutoPlay", Private)!.Invoke(scope.Window, [true]);
                Check(coordinator.ActiveRoom?.RoomId == "advance-lobby" && GetField(scope.Window, "_playingNextTimer") == null,
                    "A passive update retried the failed viewer action after lobby adoption.");
            }
            else
            {
                typeof(MainWindow).GetMethod("PlayingNextPickAnother_Click", Private)!.Invoke(scope.Window, [card, null]);
                await Until(() => scope.Player.ShuffleNext?.ContentId == "alternate-73" && play.IsEnabled);
                Check(GetField(scope.Window, "_playingNextTimer") == null, "Pick Another used an unloaded setting.");
                scope.Wire.ReleaseBoundary.TrySetResult();
                await setting.WaitAsync(TimeSpan.FromSeconds(3));
                await Until(() => GetField(scope.Window, "_playingNextTimer") != null);
            }
            lock (scope.Wire.Requests)
                Check(failures == 1 && scope.Wire.Starts.Count == 1 && scope.Wire.Requests.Count(r => r.Path == "/api/v2/shuffles/shuffle-73/advance") == 1,
                    "Play Now was not the only shuffle advance.");
        }
        finally
        {
            scope.Player.ShuffleFailed -= Failed;
            scope.Wire.ReleaseBoundary.TrySetResult();
            scope.Wire.HoldAutoPlay = scope.Wire.FailAdvance = scope.Wire.HoldAdvance = false;
            typeof(MainWindow).GetMethod("StopPlayingNextCountdown", Private)!.Invoke(scope.Window, null);
            card.Visibility = Visibility.Collapsed;
        }
    }

    private static void CheckShuffleDiscarded(LifecycleScope scope)
    {
        Check(scope.Wire.DeletedShuffles.Count == 1 && scope.Wire.DeletedShuffles[0] == ("/api/v2/shuffles/shuffle-74", "fixture"),
            "The rejected server shuffle was not discarded under its original profile.");
    }

    private static async Task VerifyShuffleDrainAsync(LifecycleScope scope, bool playing)
    {
        scope.Wire.AcceptStart = true;
        await scope.Player.PlayAsync("boxset-film").WaitAsync(TimeSpan.FromSeconds(3));
        var session = scope.Player.Manager!.CurrentSession!;
        var generation = (long)GetField(scope.Player, "_playRequestGeneration")!;
        var drain = (long)GetField(scope.Player, "_seekRestartGeneration")!;
        var load = GetField(scope.Player, "_mpvLoadBusyRevision");
        void FinishLoad() => typeof(PlayerService).GetMethod("CompleteMpvLoadBusy", Private)!.Invoke(scope.Player, [load]);
        var coordinator = scope.Services.GetRequiredService<WatchTogetherCoordinator>();
        var room = new WatchTogetherRoomViewModel(scope.Playback, scope.Client)
        {
            RoomId = "fixture-drain", RoomToken = "synthetic-drain", ConnectionState = "connected",
            Room = new() { RoomId = "fixture-drain", Phase = playing ? "playing" : "lobby", PlaybackState = "paused",
                SelectedContentId = "boxset-film", SelectionRevision = 4 },
        };
        var gate = (SemaphoreSlim)GetField(scope.Player, "_transportRestartGate")!;
        await gate.WaitAsync();
        var pending = scope.Player.StartShuffleAsync(new("library", "74"));
        try
        {
            await Until(() => (long)GetField(scope.Player, "_seekRestartGeneration")! != drain);
            Check(!pending.IsCompleted && !scope.Player.IsShufflePlayback, "Shuffle did not wait for the transport drain.");
            coordinator.SetActiveRoom(room);
            if (playing) Check(room.AttachedSessionId == session.SessionId, "The room did not attach the outgoing session.");
            else FinishLoad();
        }
        finally { gate.Release(); }
        await pending.WaitAsync(TimeSpan.FromSeconds(3));
        if (playing) FinishLoad();
        Check(ReferenceEquals(coordinator.ActiveRoom, room) && (!playing || room.AttachedSessionId == session.SessionId) &&
            ReferenceEquals(session, scope.Player.Manager?.CurrentSession) && scope.Player.ContentId == "boxset-film" &&
            !scope.Player.IsSwitchingContent && !scope.Player.IsLoading &&
            (long)GetField(scope.Player, "_playRequestGeneration")! == generation && !scope.Player.IsShufflePlayback &&
            scope.Wire.Watches.Count == 1 && scope.Wire.Starts.Count == 1 && scope.Wire.Stops == 0,
            "A shuffle displaced a room or invalidated the outgoing load after the transport drain.");
        CheckShuffleDiscarded(scope);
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
                .AddSingleton<HomeApi>()
                .AddSingleton<CollectionsApi>().AddSingleton<EventChannelClient>().AddSingleton<ThemeService>().AddSingleton<AccessibilityService>()
                .AddSingleton<NavigationService>().AddSingleton<MainViewModel>().AddSingleton<SettingsViewModel>().AddSingleton<CardOverlayService>()
                .AddSingleton<UICustomizationService>().AddSingleton<ToastService>().AddSingleton<EpisodeSpoilerPreferences>()
                .AddSingleton<SiloPlayer.Services.SiloCast.SiloCastReceiverService>().AddSingleton<WatchTogetherCoordinator>()
                .AddSingleton(new ImageService(Path.Combine(Program.ResultDirectory, "lifecycle-images-" + Guid.NewGuid().ToString("N"))))
                .AddSingleton<ItemDetailPrefetchCache>().AddTransient<ItemDetailViewModel>().AddTransient<LibraryViewModel>()
                .AddTransient<WatchTogetherRoomViewModel>().BuildServiceProvider();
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
            Wire.HoldWatch = null; Wire.HoldCapability = Wire.HoldSettings = Wire.HoldStart = Wire.HoldStage = Wire.HoldAdvance = Wire.AcceptStart = false;
            Wire.ResumePosition = 91; Wire.WatchFailuresRemaining = 0;
            Wire.MultipartTimeline = Wire.MultipartPlayed = Wire.MissingNextMultipartProgress = false;
            Wire.ScopedMultipartInventory = false;
            Wire.HoldMultipartReplan = Wire.FailMultipartReplan = Wire.RefuseMultipartStart = false;
            Wire.MultipartPosition = 1320;
            Wire.MultipartStops.Clear();
            Wire.MultipartReplans.Clear();
            Wire.MultipartGrid = false;
            Wire.MultipartGridReads.Clear();
            Wire.WatchStarted = new(TaskCreationOptions.RunContinuationsAsynchronously); Wire.ReleaseWatch = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Wire.BoundaryStarted = new(TaskCreationOptions.RunContinuationsAsynchronously); Wire.ReleaseBoundary = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Wire.Watches.Clear(); Wire.Starts.Clear(); Wire.Stages.Clear(); Wire.Requests.Clear(); Wire.DeletedShuffles.Clear(); Wire.Stops = Wire.Suggestions = 0;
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
    internal static void EnsureNativeResolver()
    {
        if (_nativeResolverSet) return;
        _nativeResolverSet = true;
        NativeLibrary.SetDllImportResolver(typeof(MpvPlayer).Assembly, (name, _, _) => name == "libmpv-2.dll"
            ? NativeLibrary.Load(Path.Combine(Program.AppDirectory, name)) : IntPtr.Zero);
    }
}
