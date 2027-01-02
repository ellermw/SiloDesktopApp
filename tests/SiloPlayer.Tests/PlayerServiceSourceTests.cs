namespace SiloPlayer.Tests;

public sealed class PlayerServiceSourceTests
{
    [Fact]
    public void SwitchesReadTheLatestSubtitleGrantPauseAfterClaimingBusy()
    {
        var source = File.ReadAllText(Path.Combine(FindRepositoryRoot(), "src", "SiloPlayer", "Services", "PlayerService.cs"));
        foreach (var name in new[] { "SwitchVersionCoreAsync", "SwitchAudioTrackCoreAsync", "SwitchQualityTierCoreAsync" })
        {
            var start = source.IndexOf("private async Task " + name + "(", StringComparison.Ordinal);
            var claim = source.IndexOf("var busyOwner = BeginPlaybackBusy(", start, StringComparison.Ordinal);
            var load = source.IndexOf("BeginOwnedMpvLoad(", claim, StringComparison.Ordinal);
            Assert.Contains("lock (_playbackBusyLock) return inheritedGrant?.PauseIntent ?? wasPaused;", source[start..claim]);
            Assert.StartsWith("BeginOwnedMpvLoad(prepared, restorePaused: PauseIntent(),", source[load..]);
        }
        Assert.Contains("RunStreamRecoveryAsync(currentPos, \"quality-switch-failed\", manager, PauseIntent(),", source);
    }

    [Fact]
    public void PauseChangesReachGrantRepairEvenAfterTheQueuedSwitchFinishes()
    {
        var source = File.ReadAllText(Path.Combine(FindRepositoryRoot(), "src", "SiloPlayer", "Services", "PlayerService.cs"));
        var start = source.IndexOf("public void SetPaused(bool paused)", StringComparison.Ordinal);
        var end = source.IndexOf("lock (_liveSubtitleLock)", start, StringComparison.Ordinal);
        Assert.Contains("grant.PauseIntent = paused;", source[start..end]);
        Assert.DoesNotContain("grant.Finished", source[start..end]);
    }

    [Fact]
    public void NextUpChecksTheTimeWindowBeforeLookingUpTheFilePart()
    {
        var source = File.ReadAllText(Path.Combine(FindRepositoryRoot(), "src", "SiloPlayer",
            "Services", "PlayerService.NextUpPrompt.cs"));
        var window = source.IndexOf("if (!NextUpPromptTiming.IsInWindow(", StringComparison.Ordinal);
        var part = source.IndexOf("PlaybackPartSequence.PartOf(", StringComparison.Ordinal);
        Assert.True(window >= 0 && part > window);
        Assert.Contains("return false;", source[window..part]);
        Assert.Contains("!NextUpPromptTiming.HoldsForLaterPart(", source[part..]);
    }

    [Fact]
    public void PlaybackRequestDoesNotReadItsDisposableTokenSourceAfterPublication()
    {
        // CancelPendingPlayRequest may dispose the published source while
        // this request waits for the gate. Native request-supersession checks
        // cover the resulting cancellation; this guards the lifetime boundary.
        var source = File.ReadAllText(Path.Combine(FindRepositoryRoot(), "src", "SiloPlayer", "Services", "PlayerService.cs"));
        var start = source.IndexOf("private async Task PlayRequestAsync(", StringComparison.Ordinal);
        var end = source.IndexOf("private void PublishFullscreenVisualState(", start, StringComparison.Ordinal);
        var request = source[start..end];
        var publication = request.IndexOf("Interlocked.Exchange(ref _playRequestCts, ownerCts)", StringComparison.Ordinal);
        Assert.True(publication >= 0);
        Assert.InRange(request.IndexOf("ownerCts.Token", StringComparison.Ordinal), 0, publication - 1);
        Assert.DoesNotContain("ownerCts.Token", request[publication..]);
    }

    [Fact]
    public void QueuedPlayerLogsFlushOnBothUnhandledExceptionPathsAndWindowClose()
    {
        var app = File.ReadAllText(Path.Combine(FindRepositoryRoot(), "src", "SiloPlayer", "App.xaml.cs"));
        var uiHandler = app.IndexOf("this.UnhandledException +=", StringComparison.Ordinal);
        var domainHandler = app.IndexOf("AppDomain.CurrentDomain.UnhandledException +=", StringComparison.Ordinal);
        var nextHandler = app.IndexOf("TaskScheduler.UnobservedTaskException +=", StringComparison.Ordinal);
        var close = app.IndexOf("_window.Closed +=", StringComparison.Ordinal);
        var afterLaunch = app.IndexOf("private void ForwardActivationToPrimary", StringComparison.Ordinal);
        const string flushLogs = "PlayerService.FlushLogs();";
        foreach (var handler in new[] { app[uiHandler..domainHandler], app[domainHandler..nextHandler] })
        {
            var flush = handler.IndexOf(flushLogs, StringComparison.Ordinal);
            var lastCrashWrite = handler.LastIndexOf("\"crash.txt\"", StringComparison.Ordinal);
            Assert.True(lastCrashWrite >= 0 && flush > lastCrashWrite);
        }
        var closeHandler = app[close..afterLaunch];
        Assert.Contains("PlayerService.FlushLogsWithTimeout(TimeSpan.FromSeconds(2));", closeHandler);
        Assert.DoesNotContain(flushLogs, closeHandler);

        var player = File.ReadAllText(Path.Combine(FindRepositoryRoot(), "src", "SiloPlayer", "Services", "PlayerService.cs"));
        Assert.Contains("Timer _logFlushTimer = new(_ => _queuedLog.TryFlush()", player);
    }

    [Fact]
    public void LocalCaptionCycleRecordsExplicitIntentWithoutSavingPreferences()
    {
        var source = File.ReadAllText(Path.Combine(FindRepositoryRoot(), "src", "SiloPlayer", "Services", "PlayerService.cs"));
        var start = source.IndexOf("private void CycleSubtitle(bool forward)", StringComparison.Ordinal);
        var end = source.IndexOf("private sealed record SubtitleRouteSnapshot(", start, StringComparison.Ordinal);
        var cycle = source[start..end];
        var executed = cycle.IndexOf("if (selected.Sid == 0 ? actualSid > 0", StringComparison.Ordinal);
        var retire = cycle.IndexOf("Interlocked.Exchange(ref _subtitleActivationIntent, new object());", StringComparison.Ordinal);
        var intent = cycle.IndexOf("manager!.TryRecordLocalSubtitleSelection(session, selected.Track,", StringComparison.Ordinal);
        Assert.True(executed >= 0 && intent > executed && retire > intent);
        Assert.Contains("isAutomatic: false", cycle[intent..retire]);
        Assert.Contains("mpv.SetSubtitleTrack(previousSid > 0", cycle[intent..retire]);
        Assert.DoesNotContain("SaveExecutedSubtitlePreferenceAsync", cycle);
        Assert.DoesNotContain("SaveSubtitlePrefsAsync", cycle);
    }

    [Fact]
    public void SubtitleAddUsesSupportedNativeFlagsAndKeepsLanguageOnlyMetadata()
    {
        // The pinned mpv command accepts select/auto/cached; sid's "no"
        // property value is not a sub-add command flag.
        var source = File.ReadAllText(Path.Combine(FindRepositoryRoot(), "src", "SiloPlayer.Player", "MpvPlayer.cs"));
        var start = source.IndexOf("public bool AddSubtitle(", StringComparison.Ordinal);
        var end = source.IndexOf("public void ReloadSubtitle(", start, StringComparison.Ordinal);
        var method = source[start..end];
        Assert.Contains("new List<string> { \"sub-add\", url, select ? \"select\" : \"auto\" }", method);
        Assert.DoesNotContain("select ? \"select\" : \"no\"", method);
        Assert.Contains("!string.IsNullOrEmpty(title) || !string.IsNullOrEmpty(lang)", method);
        Assert.Contains("args.Add(title ?? \"\");", method);
        Assert.Contains("args.Add(lang);", method);
    }

    [Fact]
    public void FailedSubtitleReadCannotRollbackAnAcceptedFileToOutgoingIntent()
    {
        var source = File.ReadAllText(Path.Combine(FindRepositoryRoot(), "src", "SiloPlayer", "Services", "PlayerService.cs"));
        var start = source.IndexOf("private bool RestoreExecutedSubtitleSelection(", StringComparison.Ordinal);
        var end = source.IndexOf("private void ShowSubtitleSelectionUnavailable(", start, StringComparison.Ordinal);
        var method = source[start..end];
        var restore = method.IndexOf("_playbackManager!.RestoreLocalSubtitleIntent(previousIntent);", StringComparison.Ordinal);
        var condition = method.LastIndexOf("if (session != null && previousIntent != null &&", restore, StringComparison.Ordinal);
        Assert.Contains("previousIntent.MediaFileId == session.MediaFileId", method[condition..restore]);
        Assert.Contains("_pendingSubtitlePreferenceOwner = null;", method);
        Assert.DoesNotContain("RecordLocalSubtitleSelection(null", method);
    }

    [Fact]
    public void RemappedSubtitleReloadAcknowledgesOnlyItsAdmittedLogicalChoice()
    {
        var source = File.ReadAllText(Path.Combine(FindRepositoryRoot(), "src", "SiloPlayer", "Services", "PlayerService.cs"));
        var start = source.IndexOf("private async Task<bool> TrySetSubtitleTrackAndPersistAsync(", StringComparison.Ordinal);
        var end = source.IndexOf("private async Task<bool> SaveExecutedSubtitlePreferenceAsync(", start, StringComparison.Ordinal);
        var method = source[start..end];
        var ack = method.IndexOf("if (transportReloadScheduled && admittedIntent != null)", StringComparison.Ordinal);
        var oldFileGuard = method.IndexOf("manager?.CurrentSession?.MediaFileId != selectionFileId", StringComparison.Ordinal);
        Assert.InRange(ack, 0, oldFileGuard - 1);
        var receipt = method[ack..oldFileGuard];
        Assert.Contains("ReferenceEquals(selectionActivationIntent, Volatile.Read(ref _subtitleActivationIntent))", receipt);
        Assert.Contains("manager?.CaptureLocalSubtitleIntent() == admittedIntent", receipt);
        Assert.Contains("authority.ApiClient.IsCurrentIdentityContext(selectionIdentity)", receipt);
        Assert.Contains("selectionPlayGeneration == Volatile.Read(ref _playRequestGeneration)", receipt);
        Assert.Contains("selectionRoomGeneration == Volatile.Read(ref _roomPlaybackGeneration)", receipt);
        var accepted = receipt.IndexOf("return true;", StringComparison.Ordinal);
        Assert.Contains("return false;", receipt[accepted..]);
        var commonGuard = method.IndexOf("if (_closing ||", ack, StringComparison.Ordinal);
        Assert.Contains("_playbackTerminalState != null", method[commonGuard..oldFileGuard]);
    }

    [Fact]
    public void BitmapFollowupUsesRecordedIdentityAndRebindsOnlyLivePreferenceAuthority()
    {
        var source = File.ReadAllText(Path.Combine(FindRepositoryRoot(), "src", "SiloPlayer", "Services", "PlayerService.cs"));
        var start = source.IndexOf("private async Task<SubtitleTransportResult> SetBitmapSubtitleBurnInAsync(", StringComparison.Ordinal);
        var end = source.IndexOf("private async Task ReconcileDeferredSubtitleSelectionAsync(", start, StringComparison.Ordinal);
        var method = source[start..end];
        var loop = method.IndexOf("while (true)", StringComparison.Ordinal);
        Assert.Contains("manager.TryRecordLocalSubtitleSelection(session, requestedTrack, manager.IsSubtitleSelectionAutomatic)", method[..loop]);
        // The guarded API submits retained identity too, but refuses an
        // unmatched choice instead of reloading the previous burn-in grant.
        Assert.Contains("manager.ReplanCurrentSubtitleForOwnerAsync(position, CanUseReplanSession,", method[loop..]);
        Assert.Contains("TryAdoptReplanSession, replanToken)", method[loop..]);
        Assert.DoesNotContain("manager.ReplanCurrentSubtitleAsync(", method[loop..]);
        Assert.DoesNotContain("manager.ReplanRecordedSubtitleSelectionAsync(", method[loop..]);
        Assert.DoesNotContain("manager.TryRecordLocalSubtitleSelection(", method[loop..]);
        Assert.DoesNotContain("manager.ReplanSubtitleAsync(", method[loop..]);
        Assert.Contains("manager.CaptureLocalSubtitleIntent() != selectionIntent", method[loop..]);
        Assert.Contains("pendingOwner.MediaFileId == selectionIntent.MediaFileId", method[loop..]);
        Assert.Contains("_pendingSubtitlePreferenceOwner = pendingOwner with { MediaFileId = replanned.MediaFileId };", method[loop..]);
        Assert.Contains("_pendingSubtitlePreferenceIndex = resolvedIndex;", method[loop..]);
    }

    [Fact]
    public void ReplacementLoadPublishesOwnedBusyBeforeRetiringOutgoingSubtitleReads()
    {
        var source = File.ReadAllText(Path.Combine(FindRepositoryRoot(), "src", "SiloPlayer", "Services", "PlayerService.cs"));
        var start = source.IndexOf("private void BeginOwnedMpvLoad(", StringComparison.Ordinal);
        var end = source.IndexOf("private void ConfigureAudioOutput(", start, StringComparison.Ordinal);
        var method = source[start..end];
        var claim = method.IndexOf("loadBusyOwner = BeginMpvLoadBusy();", StringComparison.Ordinal);
        var retire = method.IndexOf("CancelPendingLoadedMediaInitialization();", StringComparison.Ordinal);
        Assert.InRange(claim, 0, retire - 1);
        Assert.Contains("TakeTransportPauseIntent(loadBusyOwner.Revision)", method[retire..]);
        Assert.InRange(method.IndexOf("acceptBusy?.Invoke(loadBusyOwner);", StringComparison.Ordinal), claim, retire - 1);
        var failure = method[method.IndexOf("catch", StringComparison.Ordinal)..];
        Assert.Contains("ReleasePlaybackBusy(loadBusyOwner", failure);
    }

    [Fact]
    public void SiloCastSubtitleInventoryUsesTheSameSelectionRouteAsItsControls()
    {
        var source = File.ReadAllText(Path.Combine(FindRepositoryRoot(), "src", "SiloPlayer", "Services", "PlayerService.SiloCast.cs"));
        var capture = source[..source.IndexOf("public async Task ApplySiloCastControlAsync", StringComparison.Ordinal)];
        Assert.Contains(".Where(track => HasSubtitleSelectionRoute(track, routes))", capture);
        Assert.Contains("!HasSubtitleSelectionRoute(subtitleTrack)", source);
    }

    [Fact]
    public void SubtitleReadAdmissionReleasesStateBeforeCancellationAndPrefetch()
    {
        var root = FindRepositoryRoot();
        var source = File.ReadAllText(Path.Combine(root, "src", "SiloPlayer", "Services", "PlayerService.cs"));
        var start = source.IndexOf("private Task<SubtitlePrefetchOutcome> PrefetchSubtitleSidecarForSelectionAsync(", StringComparison.Ordinal);
        var end = source.IndexOf("private async Task<SubtitlePrefetchOutcome> PrefetchSubtitleSidecarForOwnerAsync(", start, StringComparison.Ordinal);
        Assert.DoesNotContain("lock (", source[start..end]);
        Assert.Contains("PrefetchSubtitleSidecarForOwnerAsync(track, current)", source[start..end]);
        var selection = File.ReadAllText(Path.Combine(root, "src", "SiloPlayer", "Services", "PlayerService.SubtitleSelection.cs"));
        start = selection.IndexOf("private SubtitleReadOperation? BeginSubtitleRead(", StringComparison.Ordinal);
        Assert.True(start >= 0, "Read admission must support rejecting a retired owner before exchanging operations.");
        end = selection.IndexOf("private void CancelSubtitleSelectionRead()", start, StringComparison.Ordinal);
        var admission = selection[start..end];
        var gate = admission.IndexOf("lock (_subtitleTrackStateLock)", StringComparison.Ordinal);
        var gateEnd = admission.IndexOf('}', gate);
        Assert.Contains("if (current?.Invoke() == false) return null;", admission[gate..gateEnd]);
        Assert.Contains("Interlocked.Exchange(ref _subtitleReadOperation, next)", admission[gate..gateEnd]);
        Assert.True(admission.IndexOf("previous?.Cancel();", StringComparison.Ordinal) > gateEnd,
            "Cancellation callbacks must execute after releasing the state lock.");
    }

    [Fact]
    public void SubtitleAttachmentAdmissionCannotCancelAReadBeforeValidActivation()
    {
        var source = File.ReadAllText(Path.Combine(FindRepositoryRoot(), "src", "SiloPlayer", "Services", "PlayerService.cs"));
        var start = source.IndexOf("private async Task<bool> TrySetSubtitleTrackAndPersistAsync(", StringComparison.Ordinal);
        var end = source.IndexOf("private async Task<bool> SaveExecutedSubtitlePreferenceAsync(", start, StringComparison.Ordinal);
        var method = source[start..end];
        var admission = method.IndexOf("if (!CurrentPreflightChoice()) return false;", StringComparison.Ordinal);
        Assert.True(admission > 0);
        Assert.DoesNotContain("CancelSubtitleSelectionRead();", method[..admission]);
        Assert.DoesNotContain("_pendingLegacySubtitleSelection = null;", method[..admission]);
        var detached = method.IndexOf("Interlocked.Exchange(ref _subtitleReadOperation, null)", admission, StringComparison.Ordinal);
        Assert.True(detached > admission, "Read retirement must follow accepted activation under the same state lock.");
        Assert.Contains("retiredRead?.Cancel();", method[detached..], StringComparison.Ordinal);
    }

    [Fact]
    public void SubtitleAttachmentMutationLocksRecheckTheirCurrentSelectionOwner()
    {
        var source = File.ReadAllText(Path.Combine(FindRepositoryRoot(), "src", "SiloPlayer", "Services", "PlayerService.cs"));
        var start = source.IndexOf("private async Task<bool> TrySetSubtitleTrackAndPersistAsync(", StringComparison.Ordinal);
        var end = source.IndexOf("private async Task<bool> SaveExecutedSubtitlePreferenceAsync(", start, StringComparison.Ordinal);
        var method = source[start..end];
        foreach (var mutation in new[] { "_activeSubtitleServerIndex = selectedSubtitleIndex;", "mpv.SetSubtitleTrack(0);", "CommitExecutedSubtitleSelection(track);" })
        {
            var at = method.IndexOf(mutation, StringComparison.Ordinal);
            var gate = method.LastIndexOf("lock (_subtitleTrackStateLock)", at, StringComparison.Ordinal);
            Assert.True(gate >= 0 && at > gate);
            Assert.Contains("if (!CurrentReadChoice())", method[gate..at], StringComparison.Ordinal);
        }
    }

    [Fact]
    public void AudioAndQualityControlsCaptureTheirOwnerBeforeDrainingTransportWork()
    {
        var source = File.ReadAllText(Path.Combine(FindRepositoryRoot(), "src", "SiloPlayer", "Services", "PlayerService.cs"));
        foreach (var signature in new[] { "private async Task SwitchAudioTrackCoreAsync(int trackIndex", "private async Task SwitchQualityTierCoreAsync(string tierId," })
        {
            var start = source.IndexOf(signature, StringComparison.Ordinal);
            Assert.True(start >= 0, $"Missing owner-scoped control: {signature}");
            var drain = source.IndexOf("await DrainBeforePlaybackSwitchAsync(ct,", start, StringComparison.Ordinal);
            var capturedScope = source.IndexOf("var authority = _activeAuthority;", start, StringComparison.Ordinal);
            var capturedManager = source.IndexOf("var manager = _playbackManager;", start, StringComparison.Ordinal);
            Assert.True(capturedScope > start && capturedManager > start && capturedScope < drain && capturedManager < drain);
            Assert.Contains("ReferenceEquals(authority, _activeAuthority)", source[capturedScope..drain]);
            Assert.Contains("ReferenceEquals(manager, _playbackManager)", source[capturedScope..drain]);
            var drainEnd = source.IndexOf("||", drain, StringComparison.Ordinal);
            Assert.StartsWith("\n            !CurrentSwitch()", source[(drainEnd + 2)..].Replace("\r", ""));
        }
    }

    [Fact]
    public void NativeOscReceivesTheActiveApplicationAccent()
    {
        var root = FindRepositoryRoot();
        var service = File.ReadAllText(Path.Combine(root, "src", "SiloPlayer", "Services", "PlayerService.cs"));

        Assert.Contains("SendThemeToOsc();", service, StringComparison.Ordinal);
        Assert.Contains("\"osc-set-theme\"", service, StringComparison.Ordinal);
        Assert.Contains("\"AccentColor\"", service, StringComparison.Ordinal);
        Assert.Contains("\"AccentBrush\"", service, StringComparison.Ordinal);
    }

    [Fact]
    public void PlaybackInfoReceivesTheCurrentWebUiSourceFields()
    {
        var root = FindRepositoryRoot();
        var service = File.ReadAllText(Path.Combine(root, "src", "SiloPlayer", "Services", "PlayerService.cs"));

        Assert.Contains("[\"video_bitrate\"] = videoTrack?.Bitrate", service, StringComparison.Ordinal);
        Assert.Contains("[\"video_range\"] = FormatVideoRangeForHud", service, StringComparison.Ordinal);
        Assert.Contains("[\"color_range\"] = videoTrack?.ColorRange", service, StringComparison.Ordinal);
        var source = File.ReadAllText(Path.Combine(root, "src", "SiloPlayer.Core", "Services", "AudioTrackDisplayText.cs"));
        var populate = service.IndexOf("AudioTrackDisplayText.AddPlaybackSourceInfo(info, version, session);", StringComparison.Ordinal);
        Assert.True(populate >= 0);
        Assert.True(service.IndexOf("JsonSerializer.Serialize(info);", populate, StringComparison.Ordinal) > populate);
        Assert.Contains("info[\"audio_bitrate\"] = track?.Bitrate", source, StringComparison.Ordinal);
        Assert.Contains("info[\"audio_sample_rate\"] = track?.SampleRate", source, StringComparison.Ordinal);
    }

    [Fact]
    public void FileLoadedInitialization_CancelsStaleReloadWork()
    {
        var root = FindRepositoryRoot();
        var service = File.ReadAllText(Path.Combine(root, "src", "SiloPlayer", "Services", "PlayerService.cs"));

        Assert.Contains("StartLoadedMediaInitialization();", service, StringComparison.Ordinal);
        Assert.Contains("CancelPendingLoadedMediaInitialization();", service, StringComparison.Ordinal);
        Assert.Contains("IsLoadedMediaInitializationCurrent(generation, ownerCts)", service, StringComparison.Ordinal);
        Assert.Contains("Loaded-media initialization failed", service, StringComparison.Ordinal);
    }

    [Fact]
    public void OscSubtitleSelectionUsesTheUiDispatcher()
    {
        var source = File.ReadAllText(Path.Combine(FindRepositoryRoot(), "src", "SiloPlayer", "Services", "PlayerService.cs"));
        var start = source.IndexOf("case \"silo-subtitle-select\":", StringComparison.Ordinal);
        Assert.True(start >= 0);
        var end = source.IndexOf("case \"silo-subtitle-search\":", start, StringComparison.Ordinal);
        Assert.True(end > start);
        Assert.Contains("dispatch.TryEnqueue(() => _ = SelectSubtitleByServerIndexAsync(subIdx));", source[start..end]);
    }

    [Fact]
    public void SubtitleSlidingWindowState_IsProtectedAcrossMpvAndWorkerThreads()
    {
        var root = FindRepositoryRoot();
        var service = File.ReadAllText(Path.Combine(root, "src", "SiloPlayer", "Services", "PlayerService.cs"));

        Assert.Contains("private readonly object _subtitleTrackStateLock = new();", service, StringComparison.Ordinal);
        Assert.Contains("lock (_subtitleTrackStateLock)", service, StringComparison.Ordinal);
    }

    [Fact]
    public void PlayableHomeCardsPrefetchAndReuseWatchDetailBeforePlay()
    {
        var root = FindRepositoryRoot();
        var service = File.ReadAllText(Path.Combine(root, "src", "SiloPlayer", "Services", "PlayerService.cs"));
        var manager = File.ReadAllText(Path.Combine(root, "src", "SiloPlayer.Core", "Services", "PlaybackManager.cs"));
        var card = File.ReadAllText(Path.Combine(root, "src", "SiloPlayer", "Controls", "LandscapeCard.xaml.cs"));
        var posterCard = File.ReadAllText(Path.Combine(root, "src", "SiloPlayer", "Controls", "PosterCard.xaml.cs"));
        var libraryCard = File.ReadAllText(Path.Combine(root, "src", "SiloPlayer", "Controls", "LibraryGridCard.cs"));
        var hero = File.ReadAllText(Path.Combine(root, "src", "SiloPlayer", "Controls", "HeroCarousel.xaml.cs"));
        var detail = File.ReadAllText(Path.Combine(root, "src", "SiloPlayer", "Views", "ItemDetailPage.xaml.cs"));

        Assert.Contains("public void PrefetchWatchDetail(string? contentId,", service, StringComparison.Ordinal);
        Assert.Contains("public async Task<WatchDetailResponse> GetOrFetchWatchDetailAsync", service, StringComparison.Ordinal);
        Assert.Contains("await GetOrFetchWatchDetailCoreAsync(", service, StringComparison.Ordinal);
        Assert.Contains("consumePrefetch: true", service, StringComparison.Ordinal);
        Assert.Contains("PrefetchWatchDetailCore(contentId, _activeAuthority, watchLibraryId, fileId);", service, StringComparison.Ordinal);
        Assert.Contains("prefetchedWatchDetail.PreparedLibraryId == watchLibraryId", service, StringComparison.Ordinal);
        Assert.Contains("libraryId: watchLibraryId,", service, StringComparison.Ordinal);
        Assert.Contains("_playbackManager.UseWatchDetail(watchDetail);", service, StringComparison.Ordinal);
        Assert.Contains("public WatchDetailResponse UseWatchDetail", manager, StringComparison.Ordinal);
        Assert.Contains("QueuePlaybackPrefetch();", card, StringComparison.Ordinal);
        Assert.Contains("await Task.Delay(140, ct);", card, StringComparison.Ordinal);
        Assert.Contains("QueuePlaybackPrefetch();", posterCard, StringComparison.Ordinal);
        Assert.Contains("QueuePlaybackPrefetch();", libraryCard, StringComparison.Ordinal);
        Assert.Contains(".PrefetchWatchDetail(item.ContentId", hero, StringComparison.Ordinal);
        Assert.Contains("GetOrFetchWatchDetailAsync(contentId", detail, StringComparison.Ordinal);
        Assert.DoesNotContain("playbackApi.GetWatchDetailAsync(contentId)", detail, StringComparison.Ordinal);

        var playPrefetchIndex = service.IndexOf("PrefetchWatchDetailCore(contentId, _activeAuthority, watchLibraryId, fileId);", StringComparison.Ordinal);
        var mpvInitIndex = service.IndexOf("EnsureMpvInitialized();", playPrefetchIndex, StringComparison.Ordinal);
        var watchAwaitIndex = service.IndexOf("watchDetail = await PrepareReadAsync(ReadStartWatchAsync);", playPrefetchIndex, StringComparison.Ordinal);
        var readStartWatchIndex = service.IndexOf("Task<WatchDetailResponse> ReadStartWatchAsync(", StringComparison.Ordinal);
        Assert.InRange(readStartWatchIndex, 0, playPrefetchIndex - 1);
        Assert.Contains("GetOrFetchWatchDetailCoreAsync(contentId, consumePrefetch: true", service[readStartWatchIndex..playPrefetchIndex]);
        Assert.True(playPrefetchIndex >= 0 && mpvInitIndex > playPrefetchIndex && watchAwaitIndex > mpvInitIndex,
            "First-play libmpv initialization should overlap the in-flight watch-detail request.");
        Assert.Contains("mpv.SendScriptMessage(\"osc-set-loading\", \"true\")", service, StringComparison.Ordinal);
        Assert.Contains("mpv.SendScriptMessage(\"osc-set-transport-reloading\", \"true\")", service, StringComparison.Ordinal);
        Assert.Contains("_mpv?.SendScriptMessage(\"osc-set-loading\", \"false\")", service, StringComparison.Ordinal);
        Assert.Contains("_mpv?.SendScriptMessage(\"osc-set-transport-reloading\", \"false\")", service, StringComparison.Ordinal);
        Assert.Contains("_mpv?.SendScriptMessage(\"osc-set-buffering\", buffering ? \"true\" : \"false\")", service, StringComparison.Ordinal);

        var fileLoadedHandler = service.IndexOf("_mpvFileLoadedHandler = () =>", StringComparison.Ordinal);
        var firstFrameHandler = service.IndexOf("_mpvPlaybackRestartedHandler = () =>", fileLoadedHandler, StringComparison.Ordinal);
        var loadingDismissal = service.IndexOf("_mpv?.SendScriptMessage(\"osc-set-loading\", \"false\")", fileLoadedHandler, StringComparison.Ordinal);
        Assert.True(fileLoadedHandler >= 0 && firstFrameHandler > fileLoadedHandler && loadingDismissal > firstFrameHandler,
            "The startup surface must remain visible through FILE_LOADED and dismiss at PLAYBACK_RESTART (first output frame)." );

        // Session identity, pause intent and actual menu behavior are driven by transport-reload-actual.
        var beginOwnedMpvLoad = service.IndexOf("private void BeginOwnedMpvLoad(", StringComparison.Ordinal);
        var transportReloadingInLoad = service.IndexOf("osc-set-transport-reloading\", \"true\"", beginOwnedMpvLoad, StringComparison.Ordinal);
        var loadingInLoad = service.IndexOf("osc-set-loading\", \"true\"", beginOwnedMpvLoad, StringComparison.Ordinal);
        Assert.True(beginOwnedMpvLoad >= 0 && transportReloadingInLoad > beginOwnedMpvLoad && loadingInLoad > beginOwnedMpvLoad,
            "BeginOwnedMpvLoad must distinguish startup loading from transport reloading within a framed session.");

        // A framed seek or recovery is busy from its server round trip, before any load can show the spinner.
        var seekRestart = service.IndexOf("private async Task RestartTransportForSeekAsync(", StringComparison.Ordinal);
        var seekClaim = service.IndexOf("ShowTransportReloading(mpv)", seekRestart, StringComparison.Ordinal);
        var seekReplan = service.IndexOf("manager.ReplanSeekAsync(", seekRestart, StringComparison.Ordinal);
        var recovery = service.IndexOf("private async Task RecoverInterruptedStreamCoreAsync(", StringComparison.Ordinal);
        var recoveryClaim = service.IndexOf("ShowTransportReloading(_mpv)", recovery, StringComparison.Ordinal);
        var recoveryReplan = service.IndexOf("manager.RecoverPlaybackFailureAsync(", recovery, StringComparison.Ordinal);
        Assert.True(seekRestart >= 0 && seekClaim > seekRestart && seekReplan > seekClaim &&
            recovery >= 0 && recoveryClaim > recovery && recoveryReplan > recoveryClaim,
            "Framed seek and recovery replans must claim the transparent spinner before awaiting the server.");

        var nativeMenus = File.ReadAllText(Path.Combine(root, "src", "SiloPlayer", "Services", "PlayerService.NativeMenus.cs"));
        Assert.Contains("!_sessionHasFramed", nativeMenus, StringComparison.Ordinal);
        var busyActionLine = nativeMenus.IndexOf("var busyAction", StringComparison.Ordinal);
        Assert.True(busyActionLine >= 0, "Native menu busy guard must exist.");
        var busyActionEnd = nativeMenus.IndexOf(';', busyActionLine);
        var busyGuard = nativeMenus[busyActionLine..busyActionEnd];
        Assert.True(busyGuard.Contains("_sessionHasFramed"),
            "Native menu admission must allow menus during transport reloading when the session has framed.");
        var audioMenuStart = nativeMenus.IndexOf("private PlaybackChoiceMenu? CreateNativeAudioMenu(", StringComparison.Ordinal);
        var audioMenuEnd = nativeMenus.IndexOf("private async Task SelectNativeAudioAsync(", StringComparison.Ordinal);
        Assert.True(audioMenuStart >= 0 && audioMenuEnd > audioMenuStart, "Native Audio menu factory must exist.");
        var audioMenu = nativeMenus[audioMenuStart..audioMenuEnd];
        Assert.True(audioMenu.Contains("IsEnabled = openedIdle") && audioMenu.Contains("openedIdle == TransportIdle()"),
            "Audio rows opened during a continuing reload must be disabled with a reason and retire on the busy/idle transition.");


    }

    [Fact]
    public void HlsAndRemuxEmbeddedSubtitlesLoadTheCompleteSidecarWhileDirectPlayStaysNative()
    {
        var root = FindRepositoryRoot();
        var source = File.ReadAllText(Path.Combine(root, "src", "SiloPlayer", "Services", "PlayerService.cs"));

        Assert.Contains("CanUseNativeEmbeddedSubtitleTrack()", source, StringComparison.Ordinal);
        Assert.Contains("TransportKind == PlaybackTransportKind.DirectProgressive", source, StringComparison.Ordinal);
        Assert.Contains("SelectSubtitleSidecar(track, CurrentSelection)", source, StringComparison.Ordinal);
        // The server windows embedded text extraction only for an explicit
        // position/duration, and nothing slides a window during playback
        // (the XAML overlay tick that once did is never activated). A windowed
        // sidecar therefore lost every cue ~10 minutes after selection.
        // The complete track is downloaded first; a failed prefetch must not
        // repeat the same remote request synchronously in sub-add.
        Assert.Contains("if (!_prefetchedSubtitleFiles.TryGetValue(track.Index, out var local)) return false;", source, StringComparison.Ordinal);
        Assert.Contains("source = local;", source, StringComparison.Ordinal);
        var sidecar = source[source.IndexOf("private bool SelectSubtitleSidecar(", StringComparison.Ordinal)..];
        sidecar = sidecar[..sidecar.IndexOf("private long CurrentSubtitleSidecarGeneration()", StringComparison.Ordinal)];
        var add = sidecar.IndexOf("mpv.AddSubtitle(source, label, track.Language, select: false)", StringComparison.Ordinal);
        var ownerCheck = sidecar.IndexOf("if (!currentSelection() || !added || newIds.Length != 1)", add, StringComparison.Ordinal);
        var retain = sidecar.IndexOf("var retainedSid = (int)Math.Round(mpv.GetPropertyDouble(\"sid\"));", ownerCheck, StringComparison.Ordinal);
        var cleanup = sidecar.IndexOf("foreach (var addedSid in newIds) mpv.RemoveSubtitle(addedSid);", ownerCheck, StringComparison.Ordinal);
        var restore = sidecar.IndexOf("mpv.SetSubtitleTrack(retainedSid);", cleanup, StringComparison.Ordinal);
        var select = sidecar.IndexOf("mpv.SetSubtitleTrack(sid);", restore, StringComparison.Ordinal);
        Assert.True(add >= 0 && ownerCheck > add && retain > ownerCheck && cleanup > retain && restore > cleanup && select > restore,
            "A complete sidecar add must verify its owner and actual new native ID, removing every retired addition while preserving the latest SID.");
        Assert.Contains("fileLoadGeneration == Volatile.Read(ref _fileLoadGeneration)", sidecar[ownerCheck..retain]);
        Assert.DoesNotContain("if (added && newIds.Length == 1)", sidecar[ownerCheck..select]);
        Assert.DoesNotContain("if (_activeSubtitleServerIndex < 0)", sidecar[cleanup..select]);
        Assert.Contains("if (!File.Exists(source)) return false;", sidecar);
        Assert.DoesNotContain("? local : pair.Value.FullUrl", sidecar);
        Assert.DoesNotContain("AppendPositionDuration", source, StringComparison.Ordinal);
        Assert.DoesNotContain("&duration=", source, StringComparison.Ordinal);
        Assert.DoesNotContain("TickSubtitleWindows", source, StringComparison.Ordinal);
    }

    [Fact]
    public void BitstreamPassthroughUsesAnAudioClockWithoutResamplingAtmos()
    {
        var root = FindRepositoryRoot();
        var source = File.ReadAllText(Path.Combine(root, "src", "SiloPlayer", "Services", "PlayerService.cs"));

        Assert.Contains("bitstream ? \"ac3,eac3,dts-hd,truehd\" : \"\"", source, StringComparison.Ordinal);
        Assert.Contains("mpv.SetProperty(\"video-sync\", \"audio\")", source, StringComparison.Ordinal);
        Assert.DoesNotContain("SetProperty(\"video-sync\", bitstream ? \"audio\" : \"display-resample\")", source, StringComparison.Ordinal);
    }

    [Fact]
    public void DetailPlaybackReusesWatchDataAndDoesNotWaitBeforeSessionReplacement()
    {
        var root = FindRepositoryRoot();
        var service = File.ReadAllText(Path.Combine(root, "src", "SiloPlayer", "Services", "PlayerService.cs"));
        var detail = File.ReadAllText(Path.Combine(root, "src", "SiloPlayer", "Views", "ItemDetailPage.xaml.cs"));

        Assert.Contains("WatchDetailResponse? prefetchedWatchDetail = null", service, StringComparison.Ordinal);
        Assert.Contains("string.Equals(prefetchedWatchDetail.ContentId, contentId, StringComparison.Ordinal)", service, StringComparison.Ordinal);
        Assert.Contains("prefetchedWatchDetail:", detail, StringComparison.Ordinal);

        var methodStart = detail.IndexOf("private void NavigateToPlayer", StringComparison.Ordinal);
        var methodEnd = detail.IndexOf("private void SetNextEpisodeHintIfApplicable", methodStart, StringComparison.Ordinal);
        Assert.True(methodStart >= 0 && methodEnd > methodStart);
        var method = detail[methodStart..methodEnd];
        Assert.DoesNotContain("Task.Delay(300)", method, StringComparison.Ordinal);
        Assert.DoesNotContain("CloseAsync()", method, StringComparison.Ordinal);
    }

    [Fact]
    public void RemuxAndHlsSeekRestartDoesNotWaitForProgressPersistence()
    {
        var root = FindRepositoryRoot();
        var source = File.ReadAllText(Path.Combine(root, "src", "SiloPlayer", "Services", "PlayerService.cs"));
        var methodStart = source.IndexOf("private async Task RestartTransportForSeekAsync", StringComparison.Ordinal);
        var methodEnd = source.IndexOf("private async Task ReportSeekProgressAsync", methodStart, StringComparison.Ordinal);
        Assert.True(methodStart >= 0 && methodEnd > methodStart);
        var method = source[methodStart..methodEnd];

        Assert.Contains("_ = ReportSeekProgressAsync(mediaPosition, seekPaused)", method, StringComparison.Ordinal);
        Assert.DoesNotContain("await ReportSeekProgressAsync(mediaPosition, seekPaused)", method, StringComparison.Ordinal);
    }

    [Fact]
    public void ExplicitPrePlaySubtitleSelectionMapsAcrossDifferentInventoryOrdering()
    {
        var root = FindRepositoryRoot();
        var source = File.ReadAllText(Path.Combine(root, "src", "SiloPlayer", "Services", "PlayerService.cs"));
        var methodStart = source.IndexOf("private void ResolveInitialSubtitleSelection", StringComparison.Ordinal);
        var methodEnd = source.IndexOf("private void ApplyPendingSubtitleSelection", methodStart, StringComparison.Ordinal);
        Assert.True(methodStart >= 0 && methodEnd > methodStart);
        var method = source[methodStart..methodEnd];

        Assert.Contains("requested.External == true ? \"external\" : \"embedded\"", method, StringComparison.Ordinal);
        Assert.DoesNotContain("sourceInventory.IndexOf(requested)", method, StringComparison.Ordinal);
        Assert.DoesNotContain("ElementAtOrDefault(sourceOrdinal)", method, StringComparison.Ordinal);
        Assert.Contains("string.Equals(track.Source, requestedSource", method, StringComparison.Ordinal);
        Assert.Contains("track.StreamIndex == streamIndex", method, StringComparison.Ordinal);
        Assert.Contains("identities.Length == 1 && !identities[0].Unplayable", method, StringComparison.Ordinal);
        Assert.Contains("if (matches.Length == 1) selectedTrack = matches[0];", method, StringComparison.Ordinal);
        Assert.Contains("track.Forced == (requested.Forced == true)", method, StringComparison.Ordinal);
        Assert.Contains("track.HearingImpaired == (requested.HearingImpaired == true)", method, StringComparison.Ordinal);
    }





    [Fact]
    public void LiveSubtitleTranslationPreservesPauseIntentWithoutRestartingPlayback()
    {
        var root = FindRepositoryRoot();
        var source = File.ReadAllText(Path.Combine(root, "src", "SiloPlayer", "Services", "PlayerService.cs"));
        var mpv = File.ReadAllText(Path.Combine(root, "src", "SiloPlayer.Player", "MpvPlayer.cs"));
        var aiDialog = File.ReadAllText(Path.Combine(root, "src", "SiloPlayer", "Controls", "SubtitleAiDialog.xaml.cs"));
        var playbackAiDialog = File.ReadAllText(Path.Combine(root, "src", "SiloPlayer", "Services", "PlaybackSubtitleAiDialog.cs"));

        Assert.Contains("subtitle_translation_started", source);
        Assert.Contains("subtitle_translation_cues", source);
        Assert.Contains("subtitle_translation_completed", source);
        Assert.Contains("subtitle_translation_failed", source);
        Assert.Contains("WEBVTT", source);
        Assert.Contains("ReloadSubtitle(_liveSubtitleSid)", source);
        Assert.Contains("RefreshSubtitlesAfterAiAsync", source);
        Assert.Contains("osc-set-translation-buffering", source);
        Assert.Contains("if (_resumeAfterLiveSubtitleBuffer)", source);
        Assert.Contains("_mpv.Pause();", source);
        var resumeStart = source.IndexOf("private void ResumeAfterLiveSubtitleBuffer(long jobId)", StringComparison.Ordinal);
        var resumeEnd = source.IndexOf("private bool TryRetainLiveSubtitleTranslationLocked", resumeStart, StringComparison.Ordinal);
        Assert.True(resumeStart >= 0 && resumeEnd > resumeStart);
        var resume = source[resumeStart..resumeEnd];
        Assert.Contains("var current = _liveSubtitleActivation?.Invoke() != false;", resume);
        Assert.Contains("if (_resumeAfterLiveSubtitleBuffer && current && (!IsWatchTogetherPlayback || !_roomPlaybackPaused))", resume);
        Assert.Contains("if (_switchingContent || IsLoading) _restorePausedAfterLoad = false;", resume);
        Assert.Contains("if (_mpv?.IsPaused == true) _mpv.Play();", resume);
        Assert.Contains("_resumeAfterLiveSubtitleBuffer = false;", resume);
        Assert.Contains("public void ReloadSubtitle(int sid)", mpv);

        var refreshStart = source.IndexOf("internal async Task RefreshSubtitlesAfterAiForOwnerAsync(", StringComparison.Ordinal);
        var refreshEnd = source.IndexOf("public Func<bool> BeginSubtitleActivationIntent()", refreshStart, StringComparison.Ordinal);
        Assert.True(refreshStart >= 0 && refreshEnd > refreshStart);
        var refresh = source[refreshStart..refreshEnd];
        Assert.DoesNotContain("SwitchVersionAsync", refresh);
        Assert.Contains("await TrySetSubtitleTrackAndPersistAsync(", refresh, StringComparison.Ordinal);
        Assert.Contains("preferred.Index + 1, preferred.Language, preferred, claimActivation: false,", refresh, StringComparison.Ordinal);
        Assert.Contains("acceptActivation: () => Current() && mayActivate?.Invoke() != false &&", refresh, StringComparison.Ordinal);
        Assert.Contains("currentOwner: currentOwner).ConfigureAwait(false);", refresh, StringComparison.Ordinal);
        var refusalGuard = source.IndexOf("if (!selected || !Current()) return;", refreshStart, StringComparison.Ordinal);
        var committedResume = source.IndexOf("ResumeAfterLiveSubtitleBuffer(liveJobId)", refusalGuard, StringComparison.Ordinal);
        var cleanup = source.IndexOf("ClearLiveSubtitleTranslationLocked(restorePreviousSubtitle: false);", committedResume, StringComparison.Ordinal);
        Assert.True(refusalGuard >= refreshStart && committedResume > refusalGuard && cleanup > committedResume);
        Assert.Contains("_executedSubtitleTrack?.Id != preferred.Id", source[refusalGuard..committedResume]);
        Assert.DoesNotContain(
            "RestorePlaybackStateAfterSubtitleChange(wasPaused, position",
            refresh,
            StringComparison.Ordinal);

        var beginStart = source.IndexOf("private void BeginLiveSubtitleTranslation", StringComparison.Ordinal);
        var beginEnd = source.IndexOf("private void ApplySubtitleTranslationCues", beginStart, StringComparison.Ordinal);
        Assert.True(beginStart >= 0 && beginEnd > beginStart);
        var begin = source[beginStart..beginEnd];
        Assert.Contains("if (_resumeAfterLiveSubtitleBuffer)", begin, StringComparison.Ordinal);
        Assert.Contains("_mpv.Pause();", begin, StringComparison.Ordinal);
        Assert.Contains("Playback pauses while the first lines are translated", aiDialog, StringComparison.Ordinal);
        Assert.Contains("MediaLanguageCatalog.Normalize(selection.SourceLanguage)", playbackAiDialog, StringComparison.Ordinal);
        Assert.Contains("MediaLanguageCatalog.Normalize(selection.TargetLanguage)", playbackAiDialog, StringComparison.Ordinal);
    }

    [Fact]
    public void RequiredTranscodeStartupFailuresDoNotFallThroughToStreamEndpoint()
    {
        var source = File.ReadAllText(Path.Combine(
            FindRepositoryRoot(),
            "src",
            "SiloPlayer",
            "Services",
            "PlayerService.cs"));

        Assert.DoesNotContain(
            """
            LogToFile("player_transcode_error.txt", ex.ToString());
                        return null;
            """,
            source);
    }

    [Fact]
    public void LogicalNaturalEndDoesNotDrivePlayerExitOrPostroll()
    {
        var source = File.ReadAllText(Path.Combine(
            FindRepositoryRoot(),
            "src",
            "SiloPlayer",
            "Services",
            "PlayerService.cs"));

        Assert.DoesNotContain("PlaybackNaturalEndDetector", source);
        Assert.DoesNotContain("HandleNaturalPlaybackEnded", source);
        Assert.DoesNotContain("Logical natural end detected", source);
        Assert.Contains("InvokeSubscribersSafely(ShowPlayingNextRequested, true", source);
        Assert.Contains("InvokeSubscribersSafely(ShowPlayingNextRequested, false", source);
        Assert.Contains("InvokeSubscribersSafely(PlaybackEnded", source);
    }

    [Fact]
    public void SeriesPostRollEntersEarlyButMarksTrueEndSeparately()
    {
        var source = File.ReadAllText(Path.Combine(
            FindRepositoryRoot(),
            "src",
            "SiloPlayer",
            "Services",
            "PlayerService.cs"));

        var methodStart = source.IndexOf("private void HandleMpvEndSignal", StringComparison.Ordinal);
        var methodEnd = source.IndexOf("private void WireMpvEvents", StringComparison.Ordinal);
        Assert.True(methodStart >= 0);
        Assert.True(methodEnd > methodStart);

        var method = source[methodStart..methodEnd];
        Assert.Contains("InvokeSubscribersSafely(ShowPlayingNextRequested, true", method);
        Assert.Contains("PlaybackTimeline.IsPrematureEnd(pos, dur,", method);
        Assert.DoesNotContain("dur * 0.95", method);

        var wireStart = methodEnd;
        var wireEnd = source.IndexOf("private void HandleMpvPlaybackError", wireStart, StringComparison.Ordinal);
        Assert.True(wireEnd > wireStart);
        var playerEvents = source[wireStart..wireEnd];
        // Next Up opens the viewer's Show Next Up lead time before the end of the file, not a fixed 30 s.
        Assert.Contains("IsNextUpPromptDue(mediaPosition)", playerEvents);
        Assert.DoesNotContain("CurrentMediaDuration - mediaPosition <= 30", playerEvents);
        Assert.Contains("InvokeSubscribersSafely(ShowPlayingNextRequested, false", playerEvents);
        Assert.Contains("PrefetchQueuedEpisodeWatchDetail();", playerEvents);
        Assert.Contains("PrefetchWatchDetailCore(NextEpisodeContentId, _activeAuthority, ActiveLibraryId);", source);
        Assert.Contains("SendScriptMessage(\"osc-set-post-roll\", \"true\")", source);
        Assert.Contains("SendScriptMessage(\"osc-set-post-roll\", \"false\")", source);
    }

    [Fact]
    public void EpisodeNavigationMetadataDoesNotSerializeIndependentSeasonRequests()
    {
        var root = FindRepositoryRoot();
        var source = File.ReadAllText(Path.Combine(root, "src", "SiloPlayer", "Services", "PlayerService.cs"));
        var methodStart = source.IndexOf("private async Task AutoDetectNextEpisodeAsync", StringComparison.Ordinal);
        var methodEnd = source.IndexOf("private void ResolveInitialSubtitleSelection", methodStart, StringComparison.Ordinal);
        Assert.True(methodStart >= 0 && methodEnd > methodStart);
        var method = source[methodStart..methodEnd];

        Assert.Contains("var episodeTasks = seasonNumbers", method, StringComparison.Ordinal);
        Assert.Contains("await Task.WhenAll(episodeTasks)", method, StringComparison.Ordinal);
        Assert.DoesNotContain("await Task.Delay(100", method, StringComparison.Ordinal);
    }

    [Fact]
    public void EpisodeNavigationIsScopedToTheCurrentContentAndRejectsLateLookups()
    {
        var root = FindRepositoryRoot();
        var source = File.ReadAllText(Path.Combine(root, "src", "SiloPlayer", "Services", "PlayerService.cs"));

        Assert.Contains("PrepareEpisodeNavigationForContent(contentId);", source);
        Assert.Contains("_episodeNavigation.PrepareFor(contentId);", source);
        Assert.Contains("IsEpisodeNavigationLookupCurrent(ownerManager, ownerContentId, ct)", source);
        Assert.Contains("_episodeNavigation.TrySetResolved(ownerContentId, previousContentId, nextTarget)", source);
        Assert.Contains("HasNextEpisodeForCurrentPlayback", source);
        Assert.Contains(
            "string.Equals(detail.Type, \"episode\", StringComparison.OrdinalIgnoreCase)",
            source);
    }

    [Fact]
    public void SubtitleSearchRefreshDoesNotRestoreTheStaleDialogOpenPosition()
    {
        var root = FindRepositoryRoot();
        var source = File.ReadAllText(Path.Combine(root, "src", "SiloPlayer", "Services", "PlayerService.cs"));
        var methodStart = source.IndexOf("private async Task ShowSubtitleSearchDialogAsync(", StringComparison.Ordinal);
        var methodEnd = source.IndexOf("private async Task ShowSubtitleAppearanceDialogAsync(", methodStart, StringComparison.Ordinal);
        Assert.True(methodStart >= 0 && methodEnd > methodStart);
        var method = source[methodStart..methodEnd];

        Assert.Contains("dialog.SubtitleDownloadStarted += () => activation = BeginSubtitleActivationIntent();", method, StringComparison.Ordinal);
        Assert.Contains("await RefreshSubtitlesAfterAiForOwnerAsync(session.MediaFileId, downloadedSubtitleId, null,", method, StringComparison.Ordinal);
        Assert.Contains("mayActivate: activation, isCurrent: snapshot.IsCurrent);", method, StringComparison.Ordinal);
        Assert.DoesNotContain(
            "RestorePlaybackStateAfterSubtitleChange(snapshot.WasPaused, snapshot.Position, allowSeek: true)",
            method,
            StringComparison.Ordinal);
    }

    [Fact]
    public void MpvEofReachedFeedsPrematureStreamRecoveryPath()
    {
        var source = File.ReadAllText(Path.Combine(
            FindRepositoryRoot(),
            "src",
            "SiloPlayer",
            "Services",
            "PlayerService.cs"));

        Assert.Contains("private Action? _mpvEofReachedHandler;", source);
        Assert.Contains("_mpv.EofReached += _mpvEofReachedHandler;", source);
        Assert.Contains("_mpv.EofReached -= _mpvEofReachedHandler;", source);
        Assert.Contains("HandleMpvEndSignal(\"eof-reached\")", source);
        Assert.Contains("HandleMpvEndSignal(\"end-file\")", source);
        Assert.Contains("RecoverInterruptedStreamAsync(pos, trigger)", source);
        Assert.DoesNotContain("_mpvPlaybackEndedHandler?.Invoke();", source);
    }

    [Fact]
    public void ActivePlaybackOwnsAndReleasesANativeWindowsDisplayWakeRequestOnTheUiThread()
    {
        var source = File.ReadAllText(Path.Combine(
            FindRepositoryRoot(),
            "src",
            "SiloPlayer",
            "Services",
            "PlayerService.cs"));

        Assert.DoesNotContain("DisplayRequest", source);
        Assert.Contains("SetThreadExecutionState(EsContinuous | EsSystemRequired | EsDisplayRequired)", source);
        Assert.Contains("SetThreadExecutionState(EsContinuous)", source);
        Assert.Contains("if (!dispatcher.HasThreadAccess)", source);
        Assert.Contains("dispatcher.TryEnqueue(() => UpdateDisplayWakeLock(active))", source);
        Assert.Contains("UpdateDisplayWakeLock(!paused", source);
        Assert.Contains("if (newState == PlayerState.Idle)", source);
        Assert.Contains("UpdateDisplayWakeLock(false);", source);

        var disposeStart = source.IndexOf("public void Dispose()", StringComparison.Ordinal);
        var disposeEnd = source.IndexOf("// ── WebSocket session control", disposeStart, StringComparison.Ordinal);
        Assert.True(disposeStart >= 0 && disposeEnd > disposeStart);
        var dispose = source[disposeStart..disposeEnd];
        Assert.Contains("UpdateDisplayWakeLock(false);", dispose, StringComparison.Ordinal);
        Assert.Contains("DisconnectWebSocket();", dispose, StringComparison.Ordinal);
        Assert.Contains("_playbackCts?.Cancel();", dispose, StringComparison.Ordinal);
    }

    [Fact]
    public void NativeOscChapterPayloadIncludesCurrentWebUiThumbnailUrl()
    {
        var source = File.ReadAllText(Path.Combine(
            FindRepositoryRoot(),
            "src",
            "SiloPlayer",
            "Services",
            "PlayerService.cs"));

        Assert.Contains("thumbnail_url = chapter.ThumbnailUrl", source);
        Assert.Contains("osc-set-chapters", source);
        Assert.Contains("LoadChapterThumbnailForOscAsync", source);
        Assert.Contains("StorageFile.GetFileFromPathAsync", source);
        Assert.Contains("BitmapDecoder.CreateAsync", source);
        Assert.Contains("BitmapPixelFormat.Bgra8", source);
        Assert.Contains("pixelData.DetachPixelData()", source);
        Assert.DoesNotContain("CanvasBitmap.LoadAsync", source);
        Assert.Contains("osc-set-chapter-thumbnail", source);
    }

    [Fact]
    public void ProgressKeepaliveFailureAttemptsSessionRecoveryBeforeClosingPlayer()
    {
        var source = File.ReadAllText(Path.Combine(
            FindRepositoryRoot(),
            "src",
            "SiloPlayer",
            "Services",
            "PlayerService.cs"));

        var methodStart = source.IndexOf("private void OnProgressReportingFailed", StringComparison.Ordinal);
        var methodEnd = source.IndexOf("private void StartPlaybackStallWatchdog", StringComparison.Ordinal);
        Assert.True(methodStart >= 0);
        Assert.True(methodEnd > methodStart);

        var method = source[methodStart..methodEnd];
        Assert.Contains("RecoverInterruptedStreamAsync(ProgressSample(_playbackManager, CurrentMediaPosition).Position, \"progress-reporting-failed\")", method);
        Assert.Contains("Reconnecting playback", method);
        Assert.DoesNotContain("CloseAsync", method);
        Assert.DoesNotContain("ShowPlaybackError", method);
    }

    [Fact]
    public void StreamRecoveryPreservesUserPauseButNotNetworkBufferingPause()
    {
        var source = File.ReadAllText(Path.Combine(
            FindRepositoryRoot(),
            "src",
            "SiloPlayer",
            "Services",
            "PlayerService.cs"));

        var methodStart = source.IndexOf("private async Task RecoverInterruptedStreamCoreAsync", StringComparison.Ordinal);
        var methodEnd = source.IndexOf("private double _resumePosition", methodStart, StringComparison.Ordinal);
        Assert.True(methodStart >= 0);
        Assert.True(methodEnd > methodStart);

        var method = source[methodStart..methodEnd];
        Assert.Contains("var restorePaused = _recoveryPauseIntentOverride ?? CaptureUserPausedState();", method);
        var captureStart = source.IndexOf("private bool CaptureUserPausedState()", StringComparison.Ordinal);
        var captureEnd = source.IndexOf("// ── State", captureStart, StringComparison.Ordinal);
        Assert.True(captureStart >= 0 && captureEnd > captureStart);
        var capture = source[captureStart..captureEnd];
        Assert.Contains("TryGetPropertyFlag(\"pause\", out var nativePaused)", capture);
        Assert.DoesNotContain("IsBufferingForCache", capture);
        Assert.Contains("if (paused && mpv?.GetPropertyFlag(\"eof-reached\") == true) return _pausedBeforeEof;", capture);
        Assert.Contains("_pausedBeforeEof = restorePaused;", source);
        Assert.Contains("(!paused || !player.GetPropertyFlag(\"eof-reached\"))", source);
        Assert.Contains("BeginMpvLoad(prepared, restorePaused);", method);
        Assert.Contains("IsPaused = restorePaused;", method);
    }

    [Fact]
    public void MpvLoadFailureRetriesBeforeWaitingForExplicitViewerAction()
    {
        var source = File.ReadAllText(Path.Combine(
            FindRepositoryRoot(),
            "src",
            "SiloPlayer",
            "Services",
            "PlayerService.cs"));

        var methodStart = source.IndexOf("private void HandleMpvPlaybackError", StringComparison.Ordinal);
        var methodEnd = source.IndexOf("// ── Content switching", methodStart, StringComparison.Ordinal);
        Assert.True(methodStart >= 0);
        Assert.True(methodEnd > methodStart);

        var method = source[methodStart..methodEnd];
        Assert.Contains("!(_completedAudiobook != null && !_transportHasFirstOutput)", method);
        Assert.Contains("RecoverInterruptedStreamAsync(mediaPosition, directTransport ? \"direct-transport-error\" : \"file-load-error\")", method);
        Assert.Contains("if (attempt == 1)", method);
        Assert.Contains("EnterPlaybackTerminalState", method);
        Assert.DoesNotContain("CloseAsync()", method);
        Assert.DoesNotContain("SetState(PlayerState.Idle)", method);
        Assert.DoesNotContain("_videoWindow?.Hide()", method);
    }

    [Fact]
    public void QualitySwitchFailureKeepsTheExistingPlaybackSession()
    {
        var source = File.ReadAllText(Path.Combine(
            FindRepositoryRoot(),
            "src",
            "SiloPlayer",
            "Services",
            "PlayerService.cs"));

        var methodStart = source.IndexOf("private async Task SwitchQualityTierCoreAsync(string tierId,", StringComparison.Ordinal);
        Assert.True(methodStart >= 0);
        var methodEnd = source.IndexOf("private async Task ShowSubtitleSearchDialogAsync", methodStart, StringComparison.Ordinal);
        Assert.True(methodEnd > methodStart);

        var method = source[methodStart..methodEnd];
        Assert.Contains("ShowNotice(title, detail, \"error\");", method);
        Assert.DoesNotContain("ShowPlaybackError(\"Transcode failed\"", method);
    }

    [Fact]
    public void AcceptedVersionAndBitmapTransportSwitchesRecoverInsteadOfClosingPlayback()
    {
        var source = File.ReadAllText(Path.Combine(
            FindRepositoryRoot(),
            "src",
            "SiloPlayer",
            "Services",
            "PlayerService.cs"));

        Assert.Contains("var replacementAccepted = false;", source, StringComparison.Ordinal);
        Assert.Contains("RecoverInterruptedStreamAsync(adopted.Position, \"version-switch-failed\")", source, StringComparison.Ordinal);
        Assert.Contains("var transportMutationAttempted = false;", source, StringComparison.Ordinal);
        Assert.Contains("RunStreamRecoveryAsync(CurrentMediaPosition, \"subtitle-switch-failed\", manager, PauseIntent(), ct)", source, StringComparison.Ordinal);
    }

    [Fact]
    public void NativeOscSubtitleSelectionPersistsTheWebUiPreferenceShape()
    {
        var source = File.ReadAllText(Path.Combine(
            FindRepositoryRoot(),
            "src",
            "SiloPlayer",
            "Services",
            "PlayerService.cs"));

        var methodStart = source.IndexOf("private async Task<bool> SelectSubtitleByServerIndexAsync", StringComparison.Ordinal);
        var methodEnd = source.IndexOf("private bool SelectSubtitleTrackForOwner(", methodStart, StringComparison.Ordinal);
        Assert.True(methodStart >= 0);
        Assert.True(methodEnd > methodStart);

        var method = source[methodStart..methodEnd];
        Assert.Contains("TrySetSubtitleTrackAndPersistAsync(serverTrackIndex < 0 ? 0 : 1, track?.Language, track)", method);
        Assert.Contains("osc-set-active-subtitle", method);
    }

    [Fact]
    public void CardLaunchedPlaybackResolvesEffectiveSubtitlePreferences()
    {
        var source = File.ReadAllText(Path.Combine(
            FindRepositoryRoot(),
            "src",
            "SiloPlayer",
            "Services",
            "PlayerService.cs"));

        var selector = File.ReadAllText(Path.Combine(
            FindRepositoryRoot(), "src", "SiloPlayer.Core", "Services", "SubtitleAutoSelect.cs"));

        Assert.Contains("ResolveInitialSubtitleSelection(", source);
        Assert.Contains("var automatic = AutomaticSubtitleOptions(watchDetail, version, session, selectedAudioTrackIndex)", source);
        Assert.Contains("SubtitleAutoSelect.Resolve(automatic)", source);
        Assert.Contains("return SubtitleAutoSelect.ForPlayback(watchDetail, version, session, defaults, showForced ?? true, selectedAudioTrackIndex)", source);
        Assert.Contains("return new Options(NormalizeSubtitleMode(mode), BuildCandidates(session.SubtitleUrls, version.SubtitleTracks),", selector);
        Assert.Contains("detail.EffectiveSubtitleTrackSignature, GrantedIndex(session), detail.SavedSubtitleTrackIndex,", selector);
        Assert.Contains("detail.EffectiveSubtitleFallbackLanguage);", selector);
        Assert.Contains("SelectSubtitleByServerIndexAsync(initialSubtitleIndex, persist: false)", source);
    }

    [Fact]
    public void PlaybackWebSocketHandlesRealtimeMarkerUpdates()
    {
        var playerService = File.ReadAllText(Path.Combine(
            FindRepositoryRoot(),
            "src",
            "SiloPlayer",
            "Services",
            "PlayerService.cs"));
        var websocket = File.ReadAllText(Path.Combine(
            FindRepositoryRoot(),
            "src",
            "SiloPlayer",
            "Services",
            "PlaybackWebSocket.cs"));

        Assert.Contains("markers_updated", playerService);
        Assert.Contains("EventReceived", websocket);
        Assert.Contains("MarkersChanged", playerService);
        Assert.Contains("ApplyRealtimeMarkersUpdated", playerService);
    }

    [Fact]
    public void PlaybackWebSocketReconnectsWithFreshTicketsUnderCapturedAuthority()
    {
        var playerService = File.ReadAllText(Path.Combine(
            FindRepositoryRoot(),
            "src",
            "SiloPlayer",
            "Services",
            "PlayerService.cs"));
        var websocket = File.ReadAllText(Path.Combine(
            FindRepositoryRoot(),
            "src",
            "SiloPlayer",
            "Services",
            "PlaybackWebSocket.cs"));

        Assert.Contains("PlaybackControlRules.ReconnectDelay(attempt, _retryAfterSeconds, _closeCode)", websocket);
        // Official socket_close.go: 4002 ends the lane, 4004 keeps backing off (PlaybackControlRulesTests).
        Assert.Contains("_closeCode = (int?)result.CloseStatus;", websocket);
        Assert.Contains("if (SiloPlayer.Core.Services.PlaybackControlRules.CloseEndsControl(_closeCode))", websocket);
        Assert.Contains("if (connected && SiloPlayer.Core.Services.PlaybackControlRules.CloseResetsBackoff(_closeCode)) attempt = 0;", websocket);
        Assert.Contains("while (!ct.IsCancellationRequested && _apiClient.IsCurrentContext(_authority))", websocket);
        Assert.Contains("CreateControlTicketAsync(_sessionId, ct)", websocket);
        Assert.Contains("ws.Options.AddSubProtocol(\"silo.ticket.\" + ticket.Ticket)", websocket);
        Assert.DoesNotContain("AppendToken", websocket);
        Assert.Contains("_seenCommandIds", websocket);
        // PB-08: the socket is built from the authority captured for this playback and kept across same-session reloads.
        Assert.Contains("var authority = _activeAuthority;", playerService);
        Assert.Contains("new PlaybackWebSocket(client, authority.PlaybackApi, sessionId)", playerService);
        Assert.Contains("current.SessionId == sessionId && current.HasAuthority(client)", playerService);
    }

    [Fact]
    public void RemotePositiveVolumeCommandAlsoUnmutesLikeCurrentWebUi()
    {
        var source = File.ReadAllText(Path.Combine(
            FindRepositoryRoot(),
            "src",
            "SiloPlayer",
            "Services",
            "PlayerService.cs"));

        Assert.Contains("case \"set_volume\":", source);
        Assert.Contains("var normalizedVolume = Math.Min(1, Math.Max(0, vol.Value));", source);
        Assert.Contains("if (normalizedVolume > 0)", source);
        Assert.Contains("_mpv?.SetMute(false);", source);
    }

    [Fact]
    public void PlayerPublishesActiveVersionMarkersToOsc()
    {
        var root = FindRepositoryRoot();
        var service = File.ReadAllText(Path.Combine(root, "src", "SiloPlayer", "Services", "PlayerService.cs"));
        var osc = File.ReadAllText(Path.Combine(root, "libs", "mpv", "scripts", "silo-osc.lua"));

        Assert.Contains("marker_segments = CurrentMarkerVersion?.MarkerSegments", service);
        Assert.Contains("intro_end = MarkerTimingFor(\"intro\")?.End", service);
        Assert.Contains("credits_end = MarkerTimingFor(\"credits\")?.End", service);
        Assert.Contains("InvokeSubscribersSafely(MarkersChanged", service);
        Assert.Contains("mp.register_script_message(\"osc-set-markers\"", osc);
        Assert.Contains("if segment.kind == kind then", osc);
        Assert.Matches(@"function state\.valid_marker_range\(first, last\)\s+return first and last and first >= 0 and last > first and last < math\.huge\s+end", osc);
        Assert.Matches(@"if state\.valid_marker_range\(a, b\) then\s+first, last = 0, 0\s+if pos >= a and pos < b then first, last = a, b; break end", osc);
    }

    [Fact]
    public void PlayerAndOscHonorAutoSkipProfilePreferences()
    {
        var root = FindRepositoryRoot();
        var service = File.ReadAllText(Path.Combine(root, "src", "SiloPlayer", "Services", "PlayerService.cs"));
        var settings = File.ReadAllText(Path.Combine(root, "src", "SiloPlayer", "Services", "PlayerService.LiveSettings.cs"));
        var osc = File.ReadAllText(Path.Combine(root, "libs", "mpv", "scripts", "silo-osc.lua"));

        Assert.Contains("playback.auto_skip_intro", service);
        Assert.Contains("playback.auto_skip_credits", service);
        Assert.Contains("GetContractEffectiveSettingsAsync(identity", service);
        Assert.Contains("fallback = new(profile?.AutoSkipIntro == true", service);
        Assert.Contains("profile?.AutoSkipCredits == true", service);
        Assert.Contains("PublishAutoSkipSettings(mpv, ReadAutoSkipSettings(settings, fallback), play, file);", service);
        Assert.Contains("ReadBool(AutoSkipCreditsSettingKey, fallback.Credits)", settings);
        Assert.Contains("if not state.ask_intro() and intro and not prompts.attempted[intro.key] and not prompts.resolved[intro.key]", osc);
        Assert.Contains("state.request_marker_skip(automatic, true)", osc);
        Assert.Contains("elseif state.auto_skip_credits and credits and not prompts.attempted[credits.key]", osc);
        Assert.Contains("if credits_marker_is_plausible() and pos >= state.credits_start and pos < state.credits_end then", osc);
        Assert.Contains("state.marker_offer(\"credits\", state.credits_start, state.credits_end, \"Skip Credits\")", osc);
        Assert.Contains("seek_and_resume(prompt.target, \"absolute+keyframes\", automatic, intent)", osc);
    }

    [Fact]
    public void PlayerAllowsNativePgsAndOscHonorsRecapMarkers()
    {
        var root = FindRepositoryRoot();
        var service = File.ReadAllText(Path.Combine(root, "src", "SiloPlayer", "Services", "PlayerService.cs"));
        var native = File.ReadAllText(Path.Combine(root, "src", "SiloPlayer", "Services", "PlayerService.NativeSubtitles.cs"));
        var osc = File.ReadAllText(Path.Combine(root, "libs", "mpv", "scripts", "silo-osc.lua"));

        Assert.Contains("playback.auto_skip_recap", service);
        Assert.Contains("recap_end = MarkerTimingFor(\"recap\")?.End", service);
        Assert.Contains("elseif not state.watch_party and state.auto_skip_recap and recap", osc);
        Assert.Contains("state.marker_offer(\"recap\", state.recap_start, state.recap_end, \"Skip Recap\")", osc);
        var bitmapStart = service.IndexOf("private static bool IsUnsupportedBitmapSubtitle(", StringComparison.Ordinal);
        var bitmapEnd = service.IndexOf("private static bool IsTranslatableSubtitleSource(", bitmapStart, StringComparison.Ordinal);
        Assert.True(bitmapStart >= 0 && bitmapEnd > bitmapStart);
        Assert.DoesNotContain("pgs", service[bitmapStart..bitmapEnd], StringComparison.OrdinalIgnoreCase);
        Assert.Contains("new SubtitleRouteSnapshot(owner.Mpv.GetEmbeddedSubtitleTracks()", native);
        Assert.Contains("owner.Mpv.HasFfmpegTrackIndices()", native);
        Assert.Contains("owner.Mpv.HasContainerTrackIds()", native);
        Assert.Matches(@"if \(ResolveNativeEmbeddedSidFromSnapshot\(track, routes\) > 0\)\s+nativeAvailable\.Add\(track\);", native);
        Assert.Contains("nativeAvailable.Contains(track) || sidecarIndices.Contains(track.Index)", native);
        Assert.Contains("? availableTracks.Add(track) : availableTracks.Remove(track)", native);
        Assert.Contains("var available = availableTracks.Contains(track);", native);
        Assert.Contains("IsEnabled: available", native);
    }

    [Fact]
    public void PlaybackSettingsAutoSkipTogglesAreEnabled()
    {
        var source = File.ReadAllText(Path.Combine(
            FindRepositoryRoot(),
            "src",
            "SiloPlayer",
            "Views",
            "SettingsPage.xaml"));

        var introStart = source.IndexOf("x:Name=\"IntroSkipModeCombo\"", StringComparison.Ordinal);
        var creditsStart = source.IndexOf("x:Name=\"AutoSkipCreditsToggle\"", StringComparison.Ordinal);
        Assert.True(introStart >= 0);
        Assert.True(creditsStart >= 0);

        var introBlock = source[introStart..Math.Min(source.Length, introStart + 300)];
        var creditsBlock = source[creditsStart..Math.Min(source.Length, creditsStart + 300)];

        Assert.DoesNotContain("IsEnabled=\"False\"", introBlock);
        Assert.DoesNotContain("IsEnabled=\"False\"", creditsBlock);
        Assert.DoesNotContain("Coming soon", source);
    }

    [Fact]
    public void NextItemStartupDoesNotWaitForSlowSessionFinalization()
    {
        var source = File.ReadAllText(Path.Combine(
            FindRepositoryRoot(),
            "src",
            "SiloPlayer",
            "Services",
            "PlayerService.cs"));

        var start = source.IndexOf("private async Task PlayCoreAsync", StringComparison.Ordinal);
        var end = source.IndexOf("private static (string Title, string Detail) DescribePlaybackError", start, StringComparison.Ordinal);
        Assert.True(start >= 0 && end > start);
        var method = source[start..end];

        Assert.Contains("retiringSessionTask = retiringManager.TryRetireSessionAsync", method);
        Assert.Contains("_ = FinishClosingSessionAsync(retiringManager, retiringSessionTask)", method);
        Assert.Contains("PlaybackFailureDescription.IsAccountLimitReason(api.ErrorCode, includeTranscode: retiringTranscode)", method);
        Assert.Contains("await retiringSessionTask.WaitAsync(requestToken)", method);
        var startupHandoffEnd = method.IndexOf("ErrorMessage = null;", StringComparison.Ordinal);
        Assert.True(startupHandoffEnd > 0);
        Assert.DoesNotContain(
            "await _playbackManager.StopSessionAsync();",
            method[..startupHandoffEnd]);
    }

    [Fact]
    public void AccountLimitDuringRetirementRetriesOnceOnlyAfterStopAndOwnerCheck()
    {
        var source = File.ReadAllText(Path.Combine(
            FindRepositoryRoot(), "src", "SiloPlayer", "Services", "PlayerService.cs"));
        var start = source.IndexOf("private async Task PlayCoreAsync", StringComparison.Ordinal);
        var end = source.IndexOf("private static (string Title, string Detail) DescribePlaybackError", start, StringComparison.Ordinal);
        Assert.True(start >= 0 && end > start);
        var method = source[start..end];

        var transcodeSnapshot = method.IndexOf("var retiringTranscode = _playbackManager?.CurrentSession?.PlayMethod == \"transcode\";", StringComparison.Ordinal);
        var stop = method.IndexOf("retiringSessionTask = retiringManager.TryRetireSessionAsync", StringComparison.Ordinal);
        Assert.True(transcodeSnapshot >= 0 && stop > transcodeSnapshot);

        const string StartChosenFile = "session = await StartChosenFileAsync();";
        var delegatedStart = method.IndexOf("return _playbackManager.StartSessionAsync(", StringComparison.Ordinal);
        var firstStart = method.IndexOf(StartChosenFile, StringComparison.Ordinal);
        Assert.True(delegatedStart >= 0 && firstStart > delegatedStart);
        var guard = method.IndexOf("catch (Exception ex) when (", firstStart, StringComparison.Ordinal);
        var wait = method.IndexOf("var retired = await retiringSessionTask.WaitAsync(requestToken);", guard, StringComparison.Ordinal);
        var ownerCheck = method.IndexOf("EnsureCurrentOwner();", wait, StringComparison.Ordinal);
        var retry = method.IndexOf(StartChosenFile, ownerCheck, StringComparison.Ordinal);
        Assert.True(firstStart >= 0 && guard > firstStart && wait > guard && ownerCheck > wait && retry > ownerCheck);

        var filter = method[guard..wait];
        Assert.DoesNotContain("retiringSessionTask.IsCompleted", filter);
        var confirmed = method.IndexOf("if (!retired)", ownerCheck, StringComparison.Ordinal);
        Assert.True(confirmed > ownerCheck && retry > confirmed);
        Assert.Contains("throw;", method[confirmed..retry]);
        Assert.Contains("ex is ApiException api && api.StatusCode == 429", filter);
        Assert.Contains("PlaybackFailureDescription.IsAccountLimitReason(api.ErrorCode, includeTranscode: retiringTranscode)", filter);
        Assert.Contains("ex is PlaybackPlanTerminalException terminal && terminal.Retryable", filter);
        Assert.Contains("PlaybackFailureDescription.IsAccountLimitReason(terminal.Reason, includeTranscode: retiringTranscode)", filter);
        var beforeRetirementGuard = method[firstStart..guard];
        Assert.Contains("when (scheduledVersion != null && candidateVersion.FileId != scheduledVersion.FileId &&", beforeRetirementGuard);
        const string PinnedStart = "session = await StartPinnedProgramAsync(scheduledVersion);";
        var pin = method.IndexOf("Task<PlaybackStartResponse> StartPinnedProgramAsync(FileVersion scheduled)", StringComparison.Ordinal);
        Assert.True(pin > delegatedStart && pin < firstStart);
        Assert.Contains("EnsureCurrentOwner();", method[pin..firstStart]);
        Assert.Contains("_playbackManager.SourceVersionPinned = true;", method[pin..firstStart]);
        Assert.Contains("candidateVersion = scheduled;", method[pin..firstStart]);
        Assert.Contains("return StartChosenFileAsync();", method[pin..firstStart]);
        Assert.Equal(1, beforeRetirementGuard.Split(PinnedStart, StringSplitOptions.None).Length - 1);
        Assert.Equal(2, method.Split(StartChosenFile, StringSplitOptions.None).Length - 1);
        Assert.Equal(2, method.Split(PinnedStart, StringSplitOptions.None).Length - 1);
        var release = method.IndexOf("await _playbackManager.TryRetireSessionAsync(", retry, StringComparison.Ordinal);
        var checkedRelease = method.IndexOf("if (!released) throw", release, StringComparison.Ordinal);
        var fallback = method.IndexOf(PinnedStart, checkedRelease, StringComparison.Ordinal);
        Assert.True(release > retry && checkedRelease > release && fallback > checkedRelease);
        Assert.Contains("EnsureCurrentOwner();", method[release..fallback]);
        Assert.DoesNotContain("while (", method[firstStart..retry]);
        Assert.DoesNotContain("for (", method[firstStart..retry]);
    }

    [Fact]
    public void AudioSwitchReplansTheV3SessionAndNeverPatchesAudioOnTheServer()
    {
        var source = File.ReadAllText(Path.Combine(
            FindRepositoryRoot(),
            "src",
            "SiloPlayer",
            "Services",
            "PlayerService.cs"));
        var methodStart = source.IndexOf("private async Task SwitchAudioTrackCoreAsync", StringComparison.Ordinal);
        var methodEnd = source.IndexOf("// ── Subtitles", methodStart, StringComparison.Ordinal);
        Assert.True(methodStart >= 0 && methodEnd > methodStart);
        var method = source[methodStart..methodEnd];

        // Every session is protocol v3: audio changes go through a replan.
        // The pre-v3 PATCH /audio path (and its recovery) no longer exists.
        Assert.Contains("manager.ReplanAudioAsync(trackIndex, currentPos, ct)", method, StringComparison.Ordinal);
        Assert.DoesNotContain("ChangeAudioTrackAsync", method, StringComparison.Ordinal);
        Assert.DoesNotContain("ApplyAudioChange", method, StringComparison.Ordinal);
    }

    [Fact]
    public void KeepaliveFailureMintsAReplacementInsteadOfReopeningAReapedSession()
    {
        var root = FindRepositoryRoot();
        var service = File.ReadAllText(Path.Combine(root, "src", "SiloPlayer", "Services", "PlayerService.cs"));
        var policy = File.ReadAllText(Path.Combine(root, "src", "SiloPlayer.Core", "Services", "PlaybackRecoveryPolicy.cs"));

        Assert.DoesNotContain("\"progress-reporting-failed\"", policy, StringComparison.Ordinal);
        Assert.Contains("!string.Equals(reason, \"progress-reporting-failed\"", service, StringComparison.Ordinal);
        Assert.Contains("manager.StartReplacementSessionAsync", service, StringComparison.Ordinal);
    }

    [Fact]
    public void PlayerCallbacksIsolateSubscribersSoUiFailuresCannotStopPlaybackStateUpdates()
    {
        var source = File.ReadAllText(Path.Combine(
            FindRepositoryRoot(),
            "src",
            "SiloPlayer",
            "Services",
            "PlayerService.cs"));

        Assert.Contains("private static void InvokeSubscribersSafely(Action? handlers", source, StringComparison.Ordinal);
        Assert.Contains("handlers.GetInvocationList().Cast<Action>()", source, StringComparison.Ordinal);
        Assert.Contains("handlers.GetInvocationList().Cast<Action<T>>()", source, StringComparison.Ordinal);
        Assert.Contains("InvokeSubscribersSafely(PositionChanged, mediaPosition", source, StringComparison.Ordinal);
        Assert.Contains("InvokeSubscribersSafely(PauseChanged, paused", source, StringComparison.Ordinal);
        Assert.Contains("InvokeSubscribersSafely(ContentLoaded", source, StringComparison.Ordinal);
        Assert.DoesNotContain("PositionChanged?.Invoke", source, StringComparison.Ordinal);
    }

    [Fact]
    public void PostRollPreviewSurvivesWindowChangesAndDisposeAlwaysRetiresTheSession()
    {
        var source = File.ReadAllText(Path.Combine(
            FindRepositoryRoot(),
            "src",
            "SiloPlayer",
            "Services",
            "PlayerService.cs"));

        Assert.Contains("else if (_postRollActive && !_postRollVideoEnded)", source, StringComparison.Ordinal);
        Assert.Contains("_videoWindow?.EnterPostRollPreview();", source, StringComparison.Ordinal);
        // Restoring the owner must not show video over the finished artwork.
        var restore = source[source.IndexOf("public void HandleWindowMinimized(bool minimized)", StringComparison.Ordinal)..];
        restore = restore[..restore.IndexOf("\n    }", StringComparison.Ordinal)];
        var ended = restore.IndexOf("else if (_postRollVideoEnded)", StringComparison.Ordinal);
        Assert.True(ended >= 0 && ended < restore.IndexOf("_videoWindow?.Show();", StringComparison.Ordinal),
            "Restoring the owner on the ended screen must keep the finished video hidden.");
        Assert.Contains("_closing = true;", source, StringComparison.Ordinal);
        Assert.Contains("_playbackManager.ProgressReportingFailed -= OnProgressReportingFailed;", source, StringComparison.Ordinal);
        Assert.DoesNotContain("if (State != PlayerState.Idle)\n        {\n            _playbackManager?.Dispose();", source.ReplaceLineEndings("\n"), StringComparison.Ordinal);
    }

    [Fact]
    public void OwnerWindowGeometryAndMinimizeTransitionsUseSeparatePlaybackPaths()
    {
        var shell = File.ReadAllText(Path.Combine(FindRepositoryRoot(), "src", "SiloPlayer", "MainWindow.xaml.cs"));
        var changed = shell[shell.IndexOf("private void OnAppWindowChanged", StringComparison.Ordinal)..
            shell.IndexOf("private async void OnWindowClosing", StringComparison.Ordinal)];
        Assert.Contains("if (minimized != _playbackOwnerMinimized)", changed);
        Assert.Contains("_playerService.HandleWindowMinimized(minimized);", changed);
        Assert.Contains("args.DidPositionChange && !args.DidSizeChange", changed);
        Assert.Contains("_playerService.HandleWindowResize();", changed);
        var resized = shell[shell.IndexOf("private void OnWindowSizeChanged", StringComparison.Ordinal)..
            shell.IndexOf("private bool _responsiveShellLayoutQueued", StringComparison.Ordinal)];
        Assert.Contains("_playerService.HandleWindowResize();", resized);
    }

    [Fact]
    public void PlayerHudUsesCurrentDynamicRangeVocabulary()
    {
        var source = File.ReadAllText(Path.Combine(
            FindRepositoryRoot(),
            "src",
            "SiloPlayer",
            "Services",
            "PlayerService.cs"));

        Assert.Contains("FormatVideoRangeForHud(version, videoTrack)", source);
        Assert.Contains("MediaVideoRange.Label(requested)", source);
        Assert.Contains("Dolby Vision {track.DolbyVision}", source);
        Assert.Contains("compactRange.StartsWith(\"DV\"", source);
        Assert.Contains("Current Silo probes may identify Dolby Vision through dv_profile", source);
        Assert.DoesNotContain("requested.Hdr ? \"HDR\"", source);
    }

    [Fact]
    public void ProgressivePlaybackUsesBitrateAwareMpvBuffering()
    {
        var root = FindRepositoryRoot();
        var service = File.ReadAllText(Path.Combine(root, "src", "SiloPlayer", "Services", "PlayerService.cs"));
        var mpv = File.ReadAllText(Path.Combine(root, "src", "SiloPlayer.Player", "MpvPlayer.cs"));

        Assert.Contains("prepared.Plan.IsHls", service);
        Assert.Contains("MpvNetworkBufferSizing.ForBitrateKbps(ActiveVersion?.Bitrate ?? 0)", service);
        Assert.Contains("mpv.ConfigureNetworkBuffer", service);
        Assert.Contains("SetProperty(\"demuxer-max-bytes\"", mpv);
        Assert.Contains("SetProperty(\"stream-buffer-size\"", mpv);
    }

    [Fact]
    public void AudioOutputPreferenceCannotRestoreFocusSensitiveDisplayClock()
    {
        var source = File.ReadAllText(Path.Combine(
            FindRepositoryRoot(),
            "src",
            "SiloPlayer",
            "Services",
            "PlayerService.cs"));

        Assert.Contains("mpv.SetProperty(\"video-sync\", \"audio\")", source, StringComparison.Ordinal);
        Assert.DoesNotContain("bitstream ? \"audio\" : \"display-resample\"", source, StringComparison.Ordinal);
    }

    [Fact]
    public void NativeOscReceivesProfileAndDeviceEffectiveAutoSkipSettings()
    {
        var source = File.ReadAllText(Path.Combine(
            FindRepositoryRoot(),
            "src",
            "SiloPlayer",
            "Services",
            "PlayerService.cs"));

        Assert.Contains("SendAutoSkipSettingsToOscAsync(ct)", source, StringComparison.Ordinal);
        Assert.Contains("GetProfilesAsync(ct)", source, StringComparison.Ordinal);
        Assert.Contains("GetContractEffectiveSettingsAsync(identity,", source, StringComparison.Ordinal);
        var live = File.ReadAllText(Path.Combine(FindRepositoryRoot(), "src", "SiloPlayer", "Services", "PlayerService.LiveSettings.cs"));
        Assert.Contains("api.GetContractEffectiveSettingsAsync(identity, keys, ct)", live, StringComparison.Ordinal);
        Assert.Contains("osc-set-auto-skip", live, StringComparison.Ordinal);
        Assert.Contains("AutoSkipIntroSettingKey", source, StringComparison.Ordinal);
        Assert.Contains("AutoSkipRecapSettingKey", source, StringComparison.Ordinal);
        Assert.Contains("AutoSkipCreditsSettingKey", source, StringComparison.Ordinal);
    }

    [Fact]
    public void NativePlayerIsPrewarmedAfterAuthenticatedNavigationAtLowPriority()
    {
        var root = FindRepositoryRoot();
        var service = File.ReadAllText(Path.Combine(root, "src", "SiloPlayer", "Services", "PlayerService.cs"));
        var window = File.ReadAllText(Path.Combine(root, "src", "SiloPlayer", "MainWindow.xaml.cs"));

        Assert.Contains("public void Prewarm()", service);
        Assert.Contains("ResetFailedMpvInitialization", service);
        Assert.Contains("DispatcherQueuePriority.Low", window);
        Assert.Contains("() => _playerService.Prewarm()", window);
    }

    [Fact]
    public void SubtitleSelectionRestoresPreviousPlaybackStateInsteadOfPausing()
    {
        var source = File.ReadAllText(Path.Combine(
            FindRepositoryRoot(),
            "src",
            "SiloPlayer",
            "Services",
            "PlayerService.cs"));

        var methodStart = source.IndexOf(
            "public async Task SetSubtitleTrackAndPersistAsync(int mpvTrackIndex, string? language, SubtitleTrackInfo? track)",
            StringComparison.Ordinal);
        var methodEnd = source.IndexOf("private void RestorePlaybackStateAfterSubtitleChange", methodStart, StringComparison.Ordinal);
        Assert.True(methodStart >= 0 && methodEnd > methodStart);
        var method = source[methodStart..methodEnd];

        Assert.Contains("var wasPaused = CaptureUserPausedState();", method, StringComparison.Ordinal);
        Assert.Contains("var position = CurrentMediaPosition;", method, StringComparison.Ordinal);
        Assert.Contains("RestorePlaybackStateAfterSubtitleChange(wasPaused, position, allowSeek: true);", method, StringComparison.Ordinal);
        var captureStart = source.IndexOf("private bool CaptureUserPausedState()", StringComparison.Ordinal);
        var captureEnd = source.IndexOf("// ── State", captureStart, StringComparison.Ordinal);
        Assert.True(captureStart >= 0 && captureEnd > captureStart);
        var capture = source[captureStart..captureEnd];
        Assert.Contains("lock (_liveSubtitleLock)", capture, StringComparison.Ordinal);
        Assert.Contains("if (_liveSubtitleResumeCts != null && _resumeAfterLiveSubtitleBuffer) return false;", capture, StringComparison.Ordinal);
        Assert.Contains("var paused = mpv?.IsPaused ?? IsPaused;", capture, StringComparison.Ordinal);
        Assert.Contains("mpv.TryGetPropertyFlag(\"pause\", out var nativePaused)) paused = nativePaused;", capture, StringComparison.Ordinal);
        Assert.Contains("return paused;", capture, StringComparison.Ordinal);
        Assert.DoesNotContain("IsBufferingForCache", capture, StringComparison.Ordinal);

        var restoreStart = source.IndexOf("private void RestorePlaybackStateAfterSubtitleChange", StringComparison.Ordinal);
        var restoreEnd = source.IndexOf("/// <summary>", restoreStart, StringComparison.Ordinal);
        Assert.True(restoreStart >= 0 && restoreEnd > restoreStart);
        var restore = source[restoreStart..restoreEnd];
        Assert.Contains("_mpv.Play();", restore, StringComparison.Ordinal);
        Assert.Contains("_mpv.Pause();", restore, StringComparison.Ordinal);
        Assert.Contains("PlaybackTimeline.ToPlayerTime(", restore, StringComparison.Ordinal);
        Assert.Contains("QueueTransportRestartForSeek(position, forceResume: !wasPaused);", restore, StringComparison.Ordinal);
        Assert.Contains("IsPaused = wasPaused;", restore, StringComparison.Ordinal);
    }

    [Fact]
    public void LatestRemuxOrHlsSeekCanSupersedeAnInFlightRestart()
    {
        var source = File.ReadAllText(Path.Combine(
            FindRepositoryRoot(),
            "src",
            "SiloPlayer",
            "Services",
            "PlayerService.cs"));

        var methodStart = source.IndexOf("private void SeekCore(", StringComparison.Ordinal);
        var methodEnd = source.IndexOf("private void QueueTransportRestartForSeek", methodStart, StringComparison.Ordinal);
        Assert.True(methodStart >= 0 && methodEnd > methodStart);
        var method = source[methodStart..methodEnd];

        Assert.Contains(
            "var seekRestartInProgress = Volatile.Read(ref _seekRestartCts) != null;",
            method,
            StringComparison.Ordinal);
        Assert.Contains(
            "(_switchingContent && !seekRestartInProgress)",
            method,
            StringComparison.Ordinal);
        Assert.Contains("QueueTransportRestartForSeek(mediaPosition, forceResume, fast, landing);", method, StringComparison.Ordinal);
    }

    [Fact]
    public void GrowingCopyHlsNeverNativeSeeksInsideAnIncompleteProducedWindow()
    {
        var source = File.ReadAllText(Path.Combine(
            FindRepositoryRoot(),
            "src",
            "SiloPlayer",
            "Services",
            "PlayerService.cs"));

        var methodStart = source.IndexOf("private void SeekCore(", StringComparison.Ordinal);
        var methodEnd = source.IndexOf(
            "private void QueueTransportRestartForSeek",
            methodStart,
            StringComparison.Ordinal);
        Assert.True(methodStart >= 0 && methodEnd > methodStart);
        var method = source[methodStart..methodEnd];

        Assert.Contains(
            "(plan.IsHls && _canSeekAnywhere && !targetPrecedesTransportWindow)",
            method,
            StringComparison.Ordinal);
        Assert.Contains("var targetPrecedesTransportWindow = transportPosition < 0;", method);
        Assert.DoesNotContain(
            "PlaybackTimeline.IsInsideExposedWindow",
            method,
            StringComparison.Ordinal);
        Assert.Contains("plan.ContainsPlannedCopyPosition(localMediaPosition)", method, StringComparison.Ordinal);
        Assert.Contains(
            "QueueTransportRestartForSeek(mediaPosition, forceResume, fast, landing);",
            method,
            StringComparison.Ordinal);
    }

    [Fact]
    public void PreparedHlsAndAudioRestartsHonorServerLocalStartAndOrigin()
    {
        var source = File.ReadAllText(Path.Combine(
            FindRepositoryRoot(),
            "src",
            "SiloPlayer",
            "Services",
            "PlayerService.cs"));

        // v3 plans carry the transport-local start and timeline offset.
        Assert.Contains(
            ": Math.Max(0, session.PlayerStartSeconds),",
            source,
            StringComparison.Ordinal);
        Assert.Contains(
            "TimelineOffsetSeconds: Math.Max(0, session.TimelineOffsetSeconds),",
            source,
            StringComparison.Ordinal);
        Assert.Contains(
            "QueueTransportRestartForSeek(position, forceResume: !wasPaused);",
            source,
            StringComparison.Ordinal);
        Assert.Contains(
            "PlaybackTimeline.ToPlayerTime(",
            source,
            StringComparison.Ordinal);
    }

    [Fact]
    public void NewPlaybackDoesNotInheritThePreviousSessionsManualQualityTier()
    {
        var source = File.ReadAllText(Path.Combine(
            FindRepositoryRoot(),
            "src",
            "SiloPlayer",
            "Services",
            "PlayerService.cs"));

        Assert.True(
            source.Split("_activeQualityTier = \"original\";", StringSplitOptions.None).Length - 1 >= 3,
            "The quality tier must be initialized and reset at both playback start and teardown.");
        // The v3 plan reports the active quality; the client does not pick one.
        Assert.Contains("_activeQualityTier = session.ActiveQuality;", source, StringComparison.Ordinal);
    }

    [Fact]
    public void SubtitleDialogsRestorePlaybackSurfaceWithoutRestartingCurrentStream()
    {
        var source = File.ReadAllText(Path.Combine(
            FindRepositoryRoot(),
            "src",
            "SiloPlayer",
            "Services",
            "PlayerService.cs"));

        Assert.Contains("private sealed record PlaybackUiSnapshot(PlaybackAuthorityScope Authority, PlaybackManager? Manager,", source, StringComparison.Ordinal);
        Assert.Contains("!ReferenceEquals(snapshot.Authority, _activeAuthority)", source, StringComparison.Ordinal);
        Assert.Contains("!ReferenceEquals(snapshot.Manager, _playbackManager)", source, StringComparison.Ordinal);
        Assert.Contains("private PlaybackUiSnapshot CapturePlaybackUiSnapshot()", source, StringComparison.Ordinal);
        Assert.Contains("private void RestorePlaybackUiSnapshot(PlaybackUiSnapshot snapshot, bool activatePlaybackSurface)", source, StringComparison.Ordinal);

        var searchStart = source.IndexOf("private async Task ShowSubtitleSearchDialogAsync(", StringComparison.Ordinal);
        var searchEnd = source.IndexOf("private async Task ShowSubtitleAppearanceDialogAsync(", searchStart, StringComparison.Ordinal);
        Assert.True(searchStart >= 0 && searchEnd > searchStart);
        var search = source[searchStart..searchEnd];
        Assert.Contains("var snapshot = CapturePlaybackUiSnapshot();", search, StringComparison.Ordinal);
        Assert.Contains("RestorePlaybackUiSnapshot(snapshot, restorePlayerInput);", search, StringComparison.Ordinal);
        Assert.Contains("dialog.SubtitleDownloadStarted += () => activation = BeginSubtitleActivationIntent();", search, StringComparison.Ordinal);
        Assert.Contains("await RefreshSubtitlesAfterAiForOwnerAsync(session.MediaFileId, downloadedSubtitleId, null,", search, StringComparison.Ordinal);
        Assert.Contains("mayActivate: activation, isCurrent: snapshot.IsCurrent);", search, StringComparison.Ordinal);
        Assert.DoesNotContain("RestorePlaybackStateAfterSubtitleChange(snapshot.WasPaused, snapshot.Position, allowSeek: true);", search, StringComparison.Ordinal);
        Assert.DoesNotContain("SwitchVersionAsync", search, StringComparison.Ordinal);
        Assert.DoesNotContain("_videoWindow?.Hide()", search, StringComparison.Ordinal);
        Assert.Contains("PlaybackDialogHost.ShowAsync", search, StringComparison.Ordinal);
        Assert.Contains("NotifySubtitleDialogClosed(snapshot, nativeRequest)", search, StringComparison.Ordinal);

        var appearanceStart = source.IndexOf("private async Task ShowSubtitleAppearanceDialogAsync(", StringComparison.Ordinal);
        var appearanceEnd = source.IndexOf("private async Task ShowSubtitleAiDialogAsync(", appearanceStart, StringComparison.Ordinal);
        Assert.True(appearanceStart >= 0 && appearanceEnd > appearanceStart);
        var appearance = source[appearanceStart..appearanceEnd];
        Assert.Contains("var snapshot = CapturePlaybackUiSnapshot();", appearance, StringComparison.Ordinal);
        Assert.Contains("RestorePlaybackUiSnapshot(snapshot, restorePlayerInput);", appearance, StringComparison.Ordinal);
        Assert.DoesNotContain("_videoWindow?.Hide()", appearance, StringComparison.Ordinal);
        Assert.Contains("PlaybackDialogHost.ShowAsync", appearance, StringComparison.Ordinal);
        Assert.Contains("NotifySubtitleDialogClosed(snapshot, nativeRequest)", appearance, StringComparison.Ordinal);

        var aiStart = source.IndexOf("private async Task ShowSubtitleAiDialogAsync(", StringComparison.Ordinal);
        var aiEnd = source.IndexOf("private sealed record PlaybackUiSnapshot", aiStart, StringComparison.Ordinal);
        Assert.True(aiStart >= 0 && aiEnd > aiStart);
        var ai = source[aiStart..aiEnd];
        Assert.Contains("var snapshot = CapturePlaybackUiSnapshot();", ai, StringComparison.Ordinal);
        Assert.Contains("RestorePlaybackUiSnapshot(snapshot, restorePlayerInput);", ai, StringComparison.Ordinal);
        Assert.DoesNotContain("_videoWindow?.Hide()", ai, StringComparison.Ordinal);
        Assert.Contains("PlaybackDialogHost.ShowAsync", ai, StringComparison.Ordinal);
        Assert.Contains("NotifySubtitleDialogClosed(snapshot, nativeRequest)", ai, StringComparison.Ordinal);

        var closeStart = source.IndexOf("private void NotifySubtitleDialogClosed(", StringComparison.Ordinal);
        var closeEnd = source.IndexOf("private void RestorePlaybackUiSnapshot(", closeStart, StringComparison.Ordinal);
        var close = source[closeStart..closeEnd];
        Assert.Contains("osc-subtitle-dialog-closed", close, StringComparison.Ordinal);
        Assert.Contains("request.OwnerToken", close, StringComparison.Ordinal);
        Assert.Contains("request.Sequence.ToString", close, StringComparison.Ordinal);
        Assert.Contains("snapshot.IsCurrent() ? \"true\" : \"false\"", close, StringComparison.Ordinal);

        var host = File.ReadAllText(Path.Combine(
            FindRepositoryRoot(),
            "src",
            "SiloPlayer",
            "Services",
            "PlaybackDialogHost.cs"));
        Assert.Contains("var (host, hostHwnd) = CreateCover(videoHwnd, root);", host, StringComparison.Ordinal);
        Assert.Contains("SetWindowLongPtrW(hwnd, GwlpHwndParent, owner);", host, StringComparison.Ordinal);
        Assert.Contains("presenter.SetBorderAndTitleBar(false, false);", host, StringComparison.Ordinal);
        Assert.Contains("SetForegroundWindow(hostHwnd);", host, StringComparison.Ordinal);
        Assert.Contains("public static async Task<bool> ShowAsync(", host, StringComparison.Ordinal);
        Assert.Contains("restorePlayerInput = !closed && GetForegroundWindow() == hostHwnd", host, StringComparison.Ordinal);
        Assert.Contains("_videoWindow?.EnterFullscreen(activate: activatePlaybackSurface);", source, StringComparison.Ordinal);
        Assert.Contains("if (restorePlayerInput)", host, StringComparison.Ordinal);
        Assert.Contains("SetForegroundWindow(videoHwnd);", host, StringComparison.Ordinal);
        Assert.Contains("CoverPlaybackSurface();", host, StringComparison.Ordinal);
        Assert.Contains("PositionCover(hostHwnd, visible ?? video);", host, StringComparison.Ordinal);
        Assert.Contains("ColorHelper.FromArgb(178, 0, 0, 0)", host, StringComparison.Ordinal);

        var aiDialogXaml = File.ReadAllText(Path.Combine(
            FindRepositoryRoot(),
            "src",
            "SiloPlayer",
            "Controls",
            "SubtitleAiDialog.xaml"));
        var aiDialogCode = File.ReadAllText(Path.Combine(
            FindRepositoryRoot(),
            "src",
            "SiloPlayer",
            "Controls",
            "SubtitleAiDialog.xaml.cs"));
        Assert.Contains("MaxWidth=\"440\"", aiDialogXaml, StringComparison.Ordinal);
        Assert.Contains("Content=\"From subtitles\"", aiDialogXaml, StringComparison.Ordinal);
        Assert.Contains("Content=\"From audio\"", aiDialogXaml, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"ErrorPanel\"", aiDialogXaml, StringComparison.Ordinal);
        Assert.Contains("await _submitAsync(selection);", aiDialogCode, StringComparison.Ordinal);
        Assert.Contains("ErrorPanel.Visibility = Visibility.Visible;", aiDialogCode, StringComparison.Ordinal);
    }

    [Fact]
    public void EpisodeHudUsesTheCurrentWebUiTitleHierarchy()
    {
        var source = File.ReadAllText(Path.Combine(
            FindRepositoryRoot(),
            "src",
            "SiloPlayer",
            "Services",
            "PlayerService.cs"));

        var localization = File.ReadAllText(Path.Combine(FindRepositoryRoot(), "src", "SiloPlayer", "Services", "PlayerService.Localization.cs"));
        // Both initial display and locale changes use the raw series/episode inputs and optional air-date fields.
        Assert.Contains("_hudEpisode = (watchDetail.SeasonNumber.Value, watchDetail.EpisodeNumber.Value, watchDetail.Title,\n                watchDetail.EpisodeLabels, watchDetail.AirDate, watchDetail.SeriesTitle);\n            UpdateHudEpisodeText();",
            source.Replace("\r\n", "\n"), StringComparison.Ordinal);
        Assert.Contains("Title = string.IsNullOrWhiteSpace(episode.SeriesTitle)\n            ? EpisodeLabels.Name(episode.Episode, episode.Title) : episode.SeriesTitle;",
            localization.Replace("\r\n", "\n"), StringComparison.Ordinal);
        Assert.Contains("Subtitle = HudEpisodeLine();", localization, StringComparison.Ordinal);
        Assert.Contains("UpdateHudEpisodeText();", localization, StringComparison.Ordinal);
    }

    [Fact]
    public void SubtitleAiEntryRequiresACompatibleCurrentMediaSource()
    {
        var root = FindRepositoryRoot();
        var service = File.ReadAllText(Path.Combine(
            root,
            "src",
            "SiloPlayer",
            "Services",
            "PlayerService.cs"));
        var dialog = File.ReadAllText(Path.Combine(
            root,
            "src",
            "SiloPlayer",
            "Services",
            "PlaybackSubtitleAiDialog.cs"));

        Assert.Contains("session?.SubtitleUrls.Any(IsTranslatableSubtitleSource) == true", service);
        Assert.Contains("currentVersion?.AudioTracks?.Count > 0", service);
        Assert.Contains(".Where(IsTranslatableSubtitleSource)", dialog);
        Assert.Contains("\"pgs\" or \"hdmv_pgs_subtitle\" or \"sup\"", service);
        Assert.Contains("\"srt\" or \"subrip\" or \"vtt\" or \"webvtt\"", dialog);
    }

    [Fact]
    public void LateProgressAndRewatchProgressAlwaysRemainResumePoints()
    {
        var root = FindRepositoryRoot();
        var service = File.ReadAllText(Path.Combine(
            root,
            "src",
            "SiloPlayer",
            "Services",
            "PlayerService.cs"));

        var methodStart = service.IndexOf("private double DetermineStartPosition", StringComparison.Ordinal);
        var methodEnd = service.IndexOf("private sealed record PreparedPlaybackTransport", methodStart, StringComparison.Ordinal);
        Assert.True(methodStart >= 0 && methodEnd > methodStart);

        var method = service[methodStart..methodEnd];
        Assert.Contains("!fromStart && watchDetail.UserData?.PositionSeconds > 0", method, StringComparison.Ordinal);
        Assert.DoesNotContain("Played != true", method, StringComparison.Ordinal);
        Assert.Contains("any nonzero position is an active resume point", method, StringComparison.Ordinal);
    }

    [Fact]
    public void ExhaustedRecoveryStaysInThePlayerUntilTheViewerExplicitlyExits()
    {
        var root = FindRepositoryRoot();
        var service = File.ReadAllText(Path.Combine(root, "src", "SiloPlayer", "Services", "PlayerService.cs"));
        var osc = File.ReadAllText(Path.Combine(root, "libs", "mpv", "scripts", "silo-osc.lua"));

        var recoveryStart = service.IndexOf("private async Task RunStreamRecoveryAsync", StringComparison.Ordinal);
        var recoveryEnd = service.IndexOf("private double _resumePosition", recoveryStart, StringComparison.Ordinal);
        Assert.True(recoveryStart >= 0 && recoveryEnd > recoveryStart);
        var recovery = service[recoveryStart..recoveryEnd];

        Assert.Contains("EnterPlaybackTerminalState", recovery, StringComparison.Ordinal);
        Assert.DoesNotContain("_ = CloseAsync()", recovery, StringComparison.Ordinal);
        Assert.Contains("osc-show-playback-failure", service, StringComparison.Ordinal);
        Assert.Contains("osc-clear-playback-failure", service, StringComparison.Ordinal);
        Assert.Contains("case \"silo-playback-retry\"", service, StringComparison.Ordinal);
        Assert.Contains("silo-playback-retry", osc, StringComparison.Ordinal);
        Assert.Contains("osc-show-playback-failure", osc, StringComparison.Ordinal);
    }

    [Fact]
    public void TerminalRetryPreservesTheOriginalRecoveryTrigger()
    {
        var source = File.ReadAllText(Path.Combine(
            FindRepositoryRoot(), "src", "SiloPlayer", "Services", "PlayerService.cs"));
        var retryStart = source.IndexOf(
            "private async Task RetryPlaybackFromTerminalAsync()",
            StringComparison.Ordinal);
        var retryEnd = source.IndexOf("private double _resumePosition", retryStart, StringComparison.Ordinal);
        Assert.True(retryStart >= 0 && retryEnd > retryStart);
        var retry = source[retryStart..retryEnd];

        Assert.Contains(
            "RecoverInterruptedStreamAsync(terminal.Position, terminal.Trigger, terminal.RestartSession)",
            retry,
            StringComparison.Ordinal);
        Assert.DoesNotContain("user-retry:", retry, StringComparison.Ordinal);
    }

    [Fact]
    public void TerminalRetryCarriesRestartIntentWhenRetirementRemovedTheCurrentSession()
    {
        var source = File.ReadAllText(Path.Combine(
            FindRepositoryRoot(), "src", "SiloPlayer", "Services", "PlayerService.cs"));
        var start = source.IndexOf("private async Task RecoverInterruptedStreamCoreAsync", StringComparison.Ordinal);
        var end = source.IndexOf("private void EnterPlaybackTerminalState", start, StringComparison.Ordinal);
        Assert.True(start >= 0 && end > start);
        var recovery = source[start..end];

        Assert.Contains("var session = manager?.CurrentSession ?? restartSession;", recovery);
        Assert.Contains("throw new PlaybackPlanTerminalException(\"session_expired\"", recovery);
        Assert.Contains("retryable: false", recovery);
        Assert.DoesNotContain("Stream recovery skipped", recovery);
        Assert.Equal(2, recovery.Split("manager.CurrentSession != null && !manager.SessionRetirementPending", StringSplitOptions.None).Length - 1);
        Assert.Contains("manager.StartReplacementSessionAsync(", recovery);
        Assert.Contains("audioTrackIndex: audioTrackIndex", recovery);
        Assert.Contains("qualityPreference: manager.QualityPreference", recovery);
        Assert.Contains("EnterPlaybackTerminalState(ex, resumePosition, reason, restorePaused, manager.CurrentSession ?? session)", recovery);

        var terminalEnd = source.IndexOf("private void ShowStartupPlaybackFailure", end, StringComparison.Ordinal);
        var terminal = source[end..terminalEnd];
        Assert.Contains("_playbackManager?.CurrentSession ?? restartSession", terminal);
        Assert.Contains("_mpv?.Pause();", terminal);
        Assert.Contains("StopPlaybackStallWatchdog();", terminal);
        Assert.Contains("RecoverInterruptedStreamAsync(terminal.Position, terminal.Trigger, terminal.RestartSession)", source);
        Assert.Contains("queuedOwner != null || restartSession != null", source);
        Assert.Contains("!ReferenceEquals(retryTerminal, _playbackTerminalState)", source);
        Assert.Contains("description = description with { CanRetry = false };", terminal);

        var failureStart = source.IndexOf("private void HandleMpvFailure", StringComparison.Ordinal);
        var failureEnd = source.IndexOf("private async Task SwitchVersionCoreAsync", failureStart, StringComparison.Ordinal);
        Assert.Contains("_closing || State == PlayerState.Idle || _playbackTerminalState != null", source[failureStart..failureEnd]);
        var endStart = source.IndexOf("private void HandleMpvEndSignal", StringComparison.Ordinal);
        var endGuard = source.IndexOf("var pos = CurrentMediaPosition;", endStart, StringComparison.Ordinal);
        Assert.Contains("_playbackTerminalState != null", source[endStart..endGuard]);
    }

    [Fact]
    public void FailedVersionSwitchCannotContinueOnARetiredOrUnconfirmedSession()
    {
        var source = File.ReadAllText(Path.Combine(
            FindRepositoryRoot(), "src", "SiloPlayer", "Services", "PlayerService.cs"));
        var start = source.IndexOf("private async Task SwitchVersionCoreAsync", StringComparison.Ordinal);
        Assert.True(start >= 0);
        var end = source.IndexOf("public Task SwitchAudioTrackAsync", start, StringComparison.Ordinal);
        Assert.True(end > start);
        var method = source[start..end];
        Assert.Contains("var previousSession = manager.CurrentSession;", method);
        Assert.Contains("var survivingSession = manager.CurrentSession;", method);
        var active = method.IndexOf("var active = manager.CurrentSession;", StringComparison.Ordinal);
        Assert.True(active >= 0);
        var adopted = method.IndexOf("var adopted = replacementAccepted || !ReferenceEquals(active, survivingSession) ? active : null;", active, StringComparison.Ordinal);
        Assert.True(adopted > active);
        var retired = method.IndexOf("if (active == null || manager.SessionRetirementPending)", adopted, StringComparison.Ordinal);
        Assert.True(retired > adopted);
        var terminal = method.IndexOf("EnterPlaybackTerminalState(ex, adopted?.Position ?? currentPos,", retired, StringComparison.Ordinal);
        Assert.True(terminal > retired);
        var accepted = method.IndexOf("else if (adopted != null && !_closing && ReferenceEquals(_playbackManager, manager))", terminal, StringComparison.Ordinal);
        Assert.True(accepted > terminal);
        Assert.Contains("\"version-switch-failed\", PauseIntent(), active ?? previousSession)", method[terminal..accepted]);
        var recovery = method.IndexOf("RecoverInterruptedStreamAsync(adopted.Position, \"version-switch-failed\")", accepted, StringComparison.Ordinal);
        Assert.True(recovery > accepted);
        var notice = method.IndexOf("ShowNotice(title, detail, \"error\")", recovery, StringComparison.Ordinal);
        Assert.True(notice > recovery);
    }

    [Fact]
    public void SeekAccountLimitsShowGuidanceWithoutFailingTheHealthyTransport()
    {
        var source = File.ReadAllText(Path.Combine(
            FindRepositoryRoot(), "src", "SiloPlayer", "Services", "PlayerService.cs"));
        var start = source.IndexOf("private async Task RestartTransportForSeekAsync", StringComparison.Ordinal);
        var end = source.IndexOf("private async Task ReportSeekProgressAsync", start, StringComparison.Ordinal);
        Assert.True(start >= 0 && end > start);
        var method = source[start..end].Replace("\r", "");
        var accountCatch = method.IndexOf("catch (Exception ex) when (", StringComparison.Ordinal);
        Assert.True(accountCatch >= 0);
        var genericCatch = method.IndexOf("catch (Exception ex)\n", accountCatch, StringComparison.Ordinal);
        Assert.True(genericCatch > accountCatch);
        var refusal = method[accountCatch..genericCatch];
        Assert.Contains("PlaybackFailureDescription.IsAccountLimitReason(terminal.Reason)", refusal);
        Assert.Contains("PlaybackFailureDescription.IsAccountLimitReason(api.ErrorCode)", refusal);
        Assert.Contains("generation == Volatile.Read(ref _seekRestartGeneration)", refusal);
        Assert.Contains("if (_idleRemuxResume.IsReopening)", refusal);
        Assert.Contains("EnterPlaybackTerminalState(ex, mediaPosition, \"idle-remux-resume\", _idleRemuxResume.DesiredPaused)", refusal);
        var healthy = refusal[refusal.IndexOf("else", StringComparison.Ordinal)..];
        Assert.Contains("if (ReleaseRefusedSeekBusy(generation) && loadingOwner != null)", healthy);
        var busy = File.ReadAllText(Path.Combine(
            FindRepositoryRoot(), "src", "SiloPlayer", "Services", "PlayerService.BusyOwnership.cs"));
        var releaseStart = busy.IndexOf("private bool ReleaseRefusedSeekBusy(long generation)", StringComparison.Ordinal);
        Assert.True(releaseStart >= 0);
        var release = busy[releaseStart..busy.IndexOf("\n    }", releaseStart, StringComparison.Ordinal)];
        Assert.Contains("lock (_playbackBusyLock)", release);
        Assert.Contains("generation != _seekRestartBusyGeneration || generation != Volatile.Read(ref _seekRestartGeneration)", release);
        Assert.Contains("var owned = _seekRestartBusyRevision == _playbackBusyRevision;", release);
        Assert.Contains("if (!owned) return false;", release);
        Assert.Contains("SetSwitchingContent(false);", release);
        Assert.Contains("IsLoading = false;", release);
        Assert.Contains("HideLoadingOverlay(loadingOwner)", healthy);
        Assert.Contains("DescribePlaybackError(ex)", healthy);
        Assert.Contains("ShowNotice(title, detail, \"error\")", healthy);
        Assert.DoesNotContain("EnterPlaybackTerminalState", healthy);
        Assert.DoesNotContain(".Pause()", healthy);
        Assert.DoesNotContain(".Play()", healthy);
        Assert.DoesNotContain("StopSession", refusal);
        Assert.DoesNotContain("Seek failed", refusal);
        Assert.DoesNotContain("RecoverInterruptedStreamAsync", refusal);
    }

    [Fact]
    public void RealtimePlanInvalidationUsesTheProtocolV3RecoveryPath()
    {
        var source = File.ReadAllText(Path.Combine(
            FindRepositoryRoot(), "src", "SiloPlayer", "Services", "PlayerService.cs"));

        Assert.Contains("case \"plan_invalidated\"", source, StringComparison.Ordinal);
        Assert.Contains("PlaybackPlanInvalidation.TryCreate", source, StringComparison.Ordinal);
        Assert.Contains("ReplanInvalidatedPlanAsync", source, StringComparison.Ordinal);
        Assert.Contains("HandlePlanInvalidationAsync", source, StringComparison.Ordinal);
        Assert.Contains("StartPlanInvalidationRecovery(invalidation);", source, StringComparison.Ordinal);
        Assert.Contains("return Complete(new CommandResult());", source, StringComparison.Ordinal);
        Assert.Contains("private async Task ObservePlanInvalidationRecoveryAsync", source, StringComparison.Ordinal);
        Assert.Contains("await _planInvalidationGate.WaitAsync", source, StringComparison.Ordinal);
        Assert.Contains("catch (Exception ex)", source, StringComparison.Ordinal);
        Assert.DoesNotContain(
            "return HandlePlanInvalidationAsync(invalidation);",
            source,
            StringComparison.Ordinal);
    }

    [Fact]
    public void EveryLoadedSuccessorRestoresOscAndReconcilesActualFullscreenState()
    {
        var source = File.ReadAllText(Path.Combine(
            FindRepositoryRoot(), "src", "SiloPlayer", "Services", "PlayerService.cs"));
        var handlerStart = source.IndexOf("_mpvFileLoadedHandler = () =>", StringComparison.Ordinal);
        var handlerEnd = source.IndexOf("_mpv.FileLoaded += _mpvFileLoadedHandler", handlerStart, StringComparison.Ordinal);
        Assert.True(handlerStart >= 0 && handlerEnd > handlerStart);
        var handler = source[handlerStart..handlerEnd];

        Assert.Contains("ReconcilePlaybackSurfaceStateAfterLoad", handler, StringComparison.Ordinal);
        var reconcileStart = source.IndexOf("private void ReconcilePlaybackSurfaceStateAfterLoad", StringComparison.Ordinal);
        var reconcileEnd = source.IndexOf("private void HandleMpvPlaybackError", reconcileStart, StringComparison.Ordinal);
        Assert.True(reconcileStart >= 0 && reconcileEnd > reconcileStart);
        var reconcile = source[reconcileStart..reconcileEnd];
        Assert.Contains("osc-set-visibility", reconcile, StringComparison.Ordinal);
        Assert.Contains("SynchronizeFullscreenState", reconcile, StringComparison.Ordinal);
        var dispatcherIndex = reconcile.IndexOf(
            "var dispatcher = App.MainWindowInstance?.DispatcherQueue;",
            StringComparison.Ordinal);
        var callbackIndex = reconcile.IndexOf("void Reconcile()", StringComparison.Ordinal);
        var oscIndex = reconcile.IndexOf("osc-set-visibility", StringComparison.Ordinal);
        var fullscreenIndex = reconcile.IndexOf("SynchronizeFullscreenState", StringComparison.Ordinal);
        Assert.True(dispatcherIndex >= 0 && callbackIndex > dispatcherIndex);
        Assert.True(oscIndex > callbackIndex);
        Assert.True(fullscreenIndex > callbackIndex);
        Assert.DoesNotContain("var actualFullscreen", reconcile, StringComparison.Ordinal);
    }

    private static string FindRepositoryRoot()
    {
        var dir = AppContext.BaseDirectory;
        while (!string.IsNullOrEmpty(dir))
        {
            if (File.Exists(Path.Combine(dir, "SiloPlayer.sln")))
                return dir;

            dir = Directory.GetParent(dir)?.FullName ?? "";
        }

        throw new InvalidOperationException("Could not find repository root.");
    }

    [Fact]
    public void SiloCastSubtitleRoutesReuseOneNativeAndUrlSnapshotPerInventory()
    {
        var root = FindRepositoryRoot();
        var source = File.ReadAllText(Path.Combine(root, "src", "SiloPlayer", "Services", "PlayerService.SiloCast.cs"));
        var start = source.IndexOf("private JsonArray CaptureCastSubtitleRows(", StringComparison.Ordinal);
        var end = source.IndexOf("public JsonObject CaptureSiloCastState()", start, StringComparison.Ordinal);
        Assert.True(start >= 0 && end > start);
        var capture = source[start..end];
        var loopStart = capture.IndexOf("foreach (var track in inventory.Where(track => HasSubtitleSelectionRoute(track, routes)))", StringComparison.Ordinal);
        Assert.True(loopStart > 0);
        Assert.Equal(1, capture[..loopStart].Split("CaptureSubtitleSelectionRoutes(inventory)", StringSplitOptions.None).Length - 1);
        var hit = capture.IndexOf("return (JsonArray)cached.Rows.DeepClone();", StringComparison.Ordinal);
        Assert.InRange(hit, 0, capture.IndexOf("CaptureSubtitleSelectionRoutes(inventory)", StringComparison.Ordinal) - 1);
        Assert.Contains("cached.NativeTracks == nativeTracks", capture[..hit]);
        Assert.Contains("NativeSubtitleInventoryMatches(inventory, cached.Inventory)", capture[..hit]);
        Assert.DoesNotContain("CaptureSubtitleSelectionRoutes(", capture[loopStart..]);

        var service = File.ReadAllText(Path.Combine(root, "src", "SiloPlayer", "Services", "PlayerService.cs"));
        var snapshotStart = service.IndexOf("private SubtitleRouteSnapshot CaptureSubtitleSelectionRoutes(", StringComparison.Ordinal);
        var snapshotEnd = service.IndexOf("internal sealed record SubtitleMenuSnapshot(", snapshotStart, StringComparison.Ordinal);
        Assert.True(snapshotStart >= 0 && snapshotEnd > snapshotStart);
        var snapshot = service[snapshotStart..snapshotEnd];
        foreach (var read in new[] { "GetEmbeddedSubtitleTracks()", "HasFfmpegTrackIndices()", "HasContainerTrackIds()", "GetSubtitleUrls(inventory)" })
        {
            Assert.Equal(1, snapshot.Split(read, StringSplitOptions.None).Length - 1);
            Assert.DoesNotContain(read, capture);
        }
        Assert.Contains("url.Scheme is \"http\" or \"https\"", snapshot);
        Assert.Contains(".Select(pair => pair.Track.Index).ToHashSet()", snapshot);
        var resolverStart = service.IndexOf("private static int ResolveNativeEmbeddedSidFromSnapshot(", StringComparison.Ordinal);
        var resolverEnd = service.IndexOf("private void SendTitleToOsc()", resolverStart, StringComparison.Ordinal);
        Assert.True(resolverStart >= 0 && resolverEnd > resolverStart);
        var resolver = service[resolverStart..resolverEnd];
        Assert.Contains("NativeSubtitleSelection.Resolve(", resolver);
        Assert.Contains("routes.EmbeddedTracks, routes.TrustworthyStreamIndex, routes.TrustworthyContainerTrackId", resolver);
        Assert.DoesNotContain("_mpv.", resolver);
        var routeStart = service.IndexOf("private static bool HasSubtitleSelectionRoute(", StringComparison.Ordinal);
        var routeEnd = service.IndexOf("private void CommitExecutedSubtitleSelection(", routeStart, StringComparison.Ordinal);
        Assert.True(routeStart >= 0 && routeEnd > routeStart);
        var route = service[routeStart..routeEnd];
        Assert.Contains("return routes.SidecarIndices.Contains(track.Index);", route);
        Assert.DoesNotContain("GetSubtitleUrls(", route);
    }

    [Fact]
    public void ManagedSubtitleUrlFallbackHasADeadlineAndNativeAddsRetainLateReplyCleanup()
    {
        var root = FindRepositoryRoot();
        var source = File.ReadAllText(Path.Combine(root, "src", "SiloPlayer", "Services", "PlayerService.cs"));
        var start = source.IndexOf("async Task<SubtitlePrefetchOutcome> ReadUrlFallbackAsync()", StringComparison.Ordinal);
        Assert.True(start >= 0, "Subtitle URL fallback method was not found.");
        var end = source.IndexOf("var read = await SubtitleSidecarReader.ReadAsync(", start, StringComparison.Ordinal);
        Assert.True(end > start, "Subtitle URL fallback method boundary was not found.");
        var fallback = source[start..end];
        Assert.Contains("private static readonly TimeSpan SubtitleUrlFallbackTimeout = TimeSpan.FromMinutes(5);", source);
        Assert.Contains("private TimeProvider _subtitleUrlFallbackTimeProvider = TimeProvider.System;", source);
        Assert.Contains("using var fallbackDeadline = new CancellationTokenSource(SubtitleUrlFallbackTimeout, _subtitleUrlFallbackTimeProvider);", fallback);
        Assert.Contains("using var fallbackBudget = CancellationTokenSource.CreateLinkedTokenSource(bounded.Token, fallbackDeadline.Token);", fallback);
        Assert.DoesNotContain("CancelAfter(TimeSpan.FromSeconds(8))", fallback);
        Assert.Contains("ShowNotice(AppStrings.Get(\"web.player.subtitles.loading\"", fallback);
        Assert.Contains("choose another subtitle to cancel this download", fallback);
        // Slow extraction must use managed HTTP: mpv's per-file socket timeout
        // can expire before headers arrive. Stream bounded bytes to disk, then
        // cache only a complete file that still belongs to this read owner.
        var download = fallback.IndexOf("await PlaybackDeliveryHttp.SendSidecarAsync(SubtitleSidecarDownloadClient, url, serverOrigin, fallbackBudget.Token)", StringComparison.Ordinal);
        Assert.True(download >= 0, "Fallback must await headers with its own cancellation budget.");
        AssertSidecarStreamsWithCallerToken();
        var busy = fallback.IndexOf("response.StatusCode is System.Net.HttpStatusCode.ServiceUnavailable or System.Net.HttpStatusCode.TooManyRequests", download, StringComparison.Ordinal);
        var success = fallback.IndexOf("response.EnsureSuccessStatusCode();", StringComparison.Ordinal);
        var declaredCap = fallback.IndexOf("if (response.Content.Headers.ContentLength > maxBytes) return limitOutcome;", StringComparison.Ordinal);
        var create = fallback.IndexOf("new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None,", StringComparison.Ordinal);
        Assert.True(busy > download && success > busy && declaredCap > success && create > declaredCap);
        Assert.Contains("SubtitleSidecarFile.DownloadExtension(response.Content.Headers.ContentType?.MediaType, url, track.Codec)", fallback);
        Assert.Contains("var maxBytes = SubtitleSidecarFile.DownloadMaxBytes(extension);", fallback);
        Assert.Contains("await response.Content.ReadAsStreamAsync(fallbackBudget.Token)", fallback);
        Assert.Contains("FileOptions.Asynchronous | FileOptions.SequentialScan", fallback);
        var bodyRead = fallback.IndexOf("await body.ReadAsync(chunk, fallbackBudget.Token)", StringComparison.Ordinal);
        var streamedCap = fallback.IndexOf("if (total + read > maxBytes) return limitOutcome;", StringComparison.Ordinal);
        var write = fallback.IndexOf("await file.WriteAsync(chunk.AsMemory(0, read), fallbackBudget.Token);", StringComparison.Ordinal);
        Assert.True(bodyRead > create && streamedCap > bodyRead && write > streamedCap);
        var ownerCheck = fallback.IndexOf("if (!CurrentOwner()) return SubtitlePrefetchOutcome.Retired;", write, StringComparison.Ordinal);
        var deadlineCheck = fallback.IndexOf("fallbackBudget.Token.ThrowIfCancellationRequested();", StringComparison.Ordinal);
        var emptyCheck = fallback.IndexOf("if (total == 0) throw new InvalidDataException(\"Empty subtitle sidecar.\");", StringComparison.Ordinal);
        var syncLock = fallback.IndexOf("lock (_subtitleSyncGate)", StringComparison.Ordinal);
        var fallbackLock = fallback.IndexOf("lock (_subtitleTrackStateLock)", download, StringComparison.Ordinal);
        var verify = fallback.IndexOf("if (generation != _subtitleSidecarGeneration || !CurrentOwner()) return SubtitlePrefetchOutcome.Retired;", StringComparison.Ordinal);
        var cache = fallback.IndexOf("_prefetchedSubtitleFiles[track.Index] = path;", StringComparison.Ordinal);
        var register = fallback.IndexOf("_subtitleSyncFiles.Add(path);", StringComparison.Ordinal);
        Assert.True(ownerCheck > write && deadlineCheck > ownerCheck && emptyCheck > deadlineCheck &&
            syncLock > emptyCheck && fallbackLock > syncLock && verify > fallbackLock &&
            cache > verify && register > cache);
        Assert.True(fallback.IndexOf("path = null;", register, StringComparison.Ordinal) > register);
        Assert.Contains("if (!CurrentOwner()) return SubtitlePrefetchOutcome.Retired;", fallback[download..busy]);
        var readOwnerStart = source.LastIndexOf("bool CurrentOwner()", start, StringComparison.Ordinal);
        Assert.True(readOwnerStart >= 0, "Fallback must retain the captured read owner.");
        var readOwner = source[readOwnerStart..start];
        Assert.Contains("fileLoadGeneration == Volatile.Read(ref _fileLoadGeneration)", readOwner);
        Assert.Contains("ReferenceEquals(session, manager?.CurrentSession)", readOwner);
        Assert.Contains("authority.ApiClient.IsCurrentContext(context)", readOwner);
        Assert.Contains("ReferenceEquals(selection, Volatile.Read(ref _subtitleReadOperation)) && !selection.Token.IsCancellationRequested", readOwner);
        Assert.Contains("if (!CurrentOwner()) return SubtitlePrefetchOutcome.Retired;", source);
        Assert.Contains("return native ? SubtitlePrefetchOutcome.Ready : SubtitlePrefetchOutcome.TimedOut;", source);
        Assert.Contains("fallbackError is OperationCanceledException ? SubtitlePrefetchOutcome.TimedOut : SubtitlePrefetchOutcome.Error", source);
        Assert.Contains("if (path != null) try { File.Delete(path); } catch { }", source);
        Assert.DoesNotContain("mpv.AddSubtitle", fallback);
        Assert.DoesNotContain("mpv.SetSubtitleTrack", fallback);
        Assert.DoesNotContain("_prefetchedSubtitleSids[track.Index] =", fallback);
        Assert.DoesNotContain("_loadedExternalSubtitleSids[track.Index] =", fallback);

        // Native asynchronous adds still retain their late-reply cleanup even
        // though managed prefetch no longer delegates network reads to them.
        var native = File.ReadAllText(Path.Combine(root, "src", "SiloPlayer.Player", "MpvPlayer.AsyncSubtitle.cs"));
        var publicStart = native.IndexOf("public async Task<int> AddSubtitleUnselectedAsync(", StringComparison.Ordinal);
        var laneStart = native.IndexOf("private async Task<(int Sid, long FileGeneration)> AddSubtitleInLaneAsync(", publicStart, StringComparison.Ordinal);
        Assert.True(publicStart >= 0 && laneStart > publicStart);
        var caller = native[publicStart..laneStart];
        Assert.Contains("pending.WaitAsync(ct)", caller);
        Assert.Contains("CleanupRetiredSubtitleAddAsync(pending)", caller);
        Assert.DoesNotContain("_asyncSubtitleAddLane.Release()", caller);
        Assert.Contains("finally { _asyncSubtitleAddLane.Release(); }", native[laneStart..]);
        Assert.Contains("await pending.ConfigureAwait(false)", native);
        Assert.Contains("sid > 0 && fileGeneration == _asyncSubtitleFileGeneration", native);
        Assert.Contains("Command(\"sub-remove\", sid.ToString", native);
        Assert.Contains("if (ct.IsCancellationRequested || fileRequest != _asyncSubtitleFileRequest || !added)", native);
    }

    private static void AssertSidecarStreamsWithCallerToken()
    {
        var delivery = File.ReadAllText(Path.Combine(FindRepositoryRoot(), "src", "SiloPlayer.Core", "Services", "PlaybackDeliveryHttp.cs"));
        Assert.Contains("SendWithRedirectsAsync(client, url, destination =>", delivery);
        Assert.Contains("CreateRequest(HttpMethod.Get, destination, serverOrigin)", delivery);
        Assert.Contains("}, ct, refresh ?", delivery);
        Assert.Contains("await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct)", delivery);
    }

    [Fact]
    public void RemoteSidecarsAreDownloadedBeforeTheSynchronousSubAdd()
    {
        var source = File.ReadAllText(Path.Combine(FindRepositoryRoot(), "src", "SiloPlayer", "Services", "PlayerService.cs"));
        var prefetchStart = source.IndexOf("private async Task<SubtitlePrefetchOutcome> PrefetchSubtitleSidecarForOwnerAsync(", StringComparison.Ordinal);
        Assert.True(prefetchStart >= 0, "Subtitle prefetch method was not found.");
        var prefetchEnd = source.IndexOf("private int ResolveNativeEmbeddedSid(", prefetchStart, StringComparison.Ordinal);
        Assert.True(prefetchEnd > prefetchStart, "Subtitle prefetch method boundary was not found.");
        var prefetch = source[prefetchStart..prefetchEnd];
        // Retry busy text with the bounded shared reader before a local add.
        // Only non-busy failures/opaque formats may use the separately bounded
        // managed disk-streaming route, never a remote native sub-add.
        Assert.Contains("SubtitleSidecarReader.ReadAsync(SubtitleSidecarDownloadClient, url, track.Codec, bounded.Token, serverOrigin: serverOrigin)", prefetch);
        Assert.Contains("HttpClient SubtitleSidecarDownloadClient = new(PlaybackDeliveryHttp.CreateHandler()) { Timeout = Timeout.InfiniteTimeSpan }", source);
        Assert.Contains("bounded.CancelAfter(TimeSpan.FromMinutes(10));", prefetch);
        Assert.DoesNotContain("CreateAuthenticatedRequest", prefetch);
        Assert.Contains("if (read.Outcome == SubtitleSidecarReadOutcome.Busy) return SubtitlePrefetchOutcome.Busy;", prefetch);
        Assert.Contains("return read.CanUseUrlFallback ? await ReadUrlFallbackAsync() : SubtitlePrefetchOutcome.Error;", prefetch);
        Assert.Contains("allowUrlFallback = !read.WasBusy;", prefetch);
        Assert.Contains("if (!allowUrlFallback) return SubtitlePrefetchOutcome.Error;", prefetch);
        Assert.Contains("await PlaybackDeliveryHttp.SendSidecarAsync(SubtitleSidecarDownloadClient, url, serverOrigin, fallbackBudget.Token)", prefetch);
        Assert.Contains("SubtitleSidecarFile.DownloadMaxBytes(extension)", prefetch);
        Assert.DoesNotContain("mpv.AddSubtitle(", prefetch);
        Assert.DoesNotContain("mpv.AddSubtitleUnselectedAsync(", prefetch);
        Assert.DoesNotContain("ReadAsByteArrayAsync", prefetch);
        // The fast text probe enforces its own buffering cap; the longer
        // fallback above streams to disk under its format-specific cap.
        var reader = File.ReadAllText(Path.Combine(FindRepositoryRoot(), "src", "SiloPlayer.Core", "Services", "SubtitleSidecarReader.cs"));
        Assert.Contains("response.Content.Headers.ContentLength > SubtitleSidecarFile.MaxBytes", reader);
        var sizeCheck = reader.IndexOf("if (buffer.Length + read > SubtitleSidecarFile.MaxBytes)", StringComparison.Ordinal);
        var textLimitFailure = reader.IndexOf("return Failure(SubtitleSidecarReadFailure.DownloadLimit);", sizeCheck, StringComparison.Ordinal);
        var bufferWrite = reader.IndexOf("buffer.Write(chunk, 0, read);", StringComparison.Ordinal);
        Assert.True(sizeCheck >= 0 && textLimitFailure > sizeCheck && bufferWrite > textLimitFailure,
            "Chunked text sidecars must enforce the cap before buffering each chunk.");
        Assert.Contains("await PlaybackDeliveryHttp.SendSidecarAsync(http, url, serverOrigin, bounded.Token)", reader);
        AssertSidecarStreamsWithCallerToken();
        Assert.DoesNotContain("CreateAuthenticatedRequest", reader);
        Assert.Contains("if (read.Failure == SubtitleSidecarReadFailure.DownloadLimit) return SubtitlePrefetchOutcome.DownloadLimit;", prefetch);
        Assert.Contains("read.Failure == SubtitleSidecarReadFailure.Timeout ? SubtitlePrefetchOutcome.TimedOut : SubtitlePrefetchOutcome.Error", prefetch);
        Assert.Contains("SubtitlePrefetchOutcome.BitmapDownloadLimit : SubtitlePrefetchOutcome.DownloadLimit", prefetch);
        Assert.Contains("if (response.Content.Headers.ContentLength > maxBytes) return limitOutcome;", prefetch);
        var streamedCap = prefetch.IndexOf("if (total + read > maxBytes) return limitOutcome;", StringComparison.Ordinal);
        var streamedWrite = prefetch.IndexOf("await file.WriteAsync(chunk.AsMemory(0, read), fallbackBudget.Token);", StringComparison.Ordinal);
        Assert.True(streamedCap >= 0 && streamedWrite > streamedCap,
            "Chunked sidecars must enforce the format-specific cap before writing each chunk.");
        Assert.DoesNotContain("ReadAsByteArrayAsync", reader);
        var write = prefetch.IndexOf("await File.WriteAllBytesAsync(path, read.Bytes!, bounded.Token);", StringComparison.Ordinal);
        Assert.True(write >= 0);
        var cacheLock = prefetch.IndexOf("lock (_subtitleTrackStateLock)", write, StringComparison.Ordinal);
        var cacheOwner = prefetch.IndexOf("if (generation != _subtitleSidecarGeneration || !CurrentOwner()) return SubtitlePrefetchOutcome.Retired;", cacheLock, StringComparison.Ordinal);
        var fileCache = prefetch.IndexOf("_prefetchedSubtitleFiles[track.Index] = path;", cacheOwner, StringComparison.Ordinal);
        Assert.True(cacheLock > write && cacheOwner > cacheLock && fileCache > cacheOwner);
        Assert.Contains("if (path != null) try { File.Delete(path); } catch { }", prefetch);
        // A timing-invalidated SID may remain applied while fresh cues load.
        // Readiness requires a non-stale applied SID, local bytes or a verified
        // unselected SID belonging to this exact native file.
        Assert.Contains("if ((_loadedExternalSubtitleSids.ContainsKey(track.Index) && !_staleExternalSubtitleIndices.Contains(track.Index)) ||\n                _prefetchedSubtitleFiles.ContainsKey(track.Index) ||\n                _prefetchedSubtitleSids.TryGetValue(track.Index, out var ready) &&\n                    ready.FileGeneration == fileLoadGeneration && mpv.GetSubtitleTrackIds(externalOnly: true).Contains(ready.Sid))\n                return SubtitlePrefetchOutcome.Ready;", prefetch.Replace("\r", ""));
        var sidecarStart = source.IndexOf("private bool SelectSubtitleSidecar(", StringComparison.Ordinal);
        Assert.True(sidecarStart >= 0 && sidecarStart < prefetchStart);
        var sidecar = source[sidecarStart..prefetchStart];
        Assert.Contains("if (!_prefetchedSubtitleFiles.TryGetValue(track.Index, out var local)) return false;", sidecar);
        Assert.Contains("if (!File.Exists(source)) return false;", sidecar);
        Assert.Contains("mpv.AddSubtitle(source, label, track.Language, select: false)", sidecar);
        Assert.DoesNotContain("AddSubtitle(pair.Value.FullUrl", sidecar);
        Assert.DoesNotContain("? local : pair.Value.FullUrl", sidecar);
        Assert.DoesNotContain("SubtitleSidecarFile.Extension(null, remote, track.Codec)", source);
        Assert.DoesNotContain("SubtitleSidecarFile.Extension(null, parsed, track.Codec)", prefetch);
        Assert.Contains("if (read.Outcome == SubtitleSidecarReadOutcome.Fallback)\n                return read.CanUseUrlFallback ? await ReadUrlFallbackAsync() : SubtitlePrefetchOutcome.Error;", prefetch.Replace("\r", ""));
        Assert.Contains("generation != _subtitleSidecarGeneration", prefetch);
        Assert.Contains("_subtitleSyncFiles.Add(path);", prefetch);
        Assert.Contains("authority.ApiClient.IsCurrentContext(context)", prefetch);
        // Same-session reloads delete and unregister this file's downloads.
        var load = source[source.IndexOf("private void LoadSubtitles()", StringComparison.Ordinal)..];
        load = load[..load.IndexOf("private static bool IsUnsupportedBitmapSubtitle(", StringComparison.Ordinal)];
        Assert.Contains("CancelSubtitleSelectionRead();", load);
        Assert.Contains("_subtitleSyncFiles.Remove(path);", load);
        Assert.Contains("File.Delete(path);", load);
        var sync = File.ReadAllText(Path.Combine(FindRepositoryRoot(), "src", "SiloPlayer", "Services", "PlayerService.SubtitleSync.cs"));
        var stop = sync[sync.IndexOf("private void StopSubtitleSync()", StringComparison.Ordinal)..];
        stop = stop[..stop.IndexOf("private void EnsureSubtitleSync()", StringComparison.Ordinal)];
        Assert.Contains("CancelSubtitleSelectionRead();", stop);
        var invalidate = stop.IndexOf("lock (_subtitleTrackStateLock)", StringComparison.Ordinal);
        var filesClear = stop.IndexOf("_subtitleSyncFiles.Clear();", StringComparison.Ordinal);
        Assert.InRange(invalidate, stop.IndexOf("lock (_subtitleSyncGate)", StringComparison.Ordinal), filesClear);
        var lockEnd = stop.IndexOf('}', invalidate);
        Assert.InRange(lockEnd, invalidate, filesClear);
        var invalidation = stop[invalidate..lockEnd];
        Assert.Contains("_prefetchedSubtitleFiles.Clear();", invalidation, StringComparison.Ordinal);
        Assert.Contains("_preparedSubtitleReload = null;", invalidation, StringComparison.Ordinal);
        Assert.Contains("_subtitleSidecarGeneration++;", invalidation, StringComparison.Ordinal);

        var persist = source[source.IndexOf("private async Task<bool> TrySetSubtitleTrackAndPersistAsync(", StringComparison.Ordinal)..];
        persist = persist[..persist.IndexOf("private bool MatchesSubtitlePreference(", StringComparison.Ordinal)];
        Assert.Contains("if (track != null && (!deferLocalSelection || manager?.CurrentSession?.IsSubtitleBurnedIn == true))", persist);
        var readiness = persist.IndexOf("await PrefetchSubtitleSidecarForSelectionAsync(track, CurrentPreflightChoice);", StringComparison.Ordinal);
        var admit = persist.IndexOf("choice.Accepted = true;", readiness, StringComparison.Ordinal);
        var readOwner = persist.IndexOf("if (!CurrentPreflightChoice()) return false;", readiness, StringComparison.Ordinal);
        var readLoad = persist.IndexOf("readLoadGeneration != Volatile.Read(ref _loadedMediaInitGeneration)", readiness, StringComparison.Ordinal);
        Assert.True(readiness >= 0 && readOwner > readiness && readLoad > readOwner && admit > readLoad);
        // A subtitle_ready refresh can reindex the retained row while prefetch
        // is in flight; ownership follows that row, not its original ordinal.
        AssertPrefetchedThenCurrentBeforeSelection(persist, "_activeSubtitleServerIndex != track.Index");
        var persistSelect = persist.IndexOf("SelectSubtitleTrackForOwner(track,", StringComparison.Ordinal);
        var persistPrefetch = persist.LastIndexOf("await PrefetchSubtitleSidecarForSelectionAsync(track, CurrentReadChoice);", persistSelect, StringComparison.Ordinal);
        Assert.Contains("currentOwner?.HasCurrentSubtitleChoice != false", persist);
        // Restoration uses the state from just before the sub-add, not from before the download.
        Assert.InRange(persist.IndexOf("wasPaused = CaptureUserPausedState();", persistPrefetch, StringComparison.Ordinal), persistPrefetch, persistSelect);
        Assert.InRange(persist.IndexOf("position = CurrentMediaPosition;", persistPrefetch, StringComparison.Ordinal), persistPrefetch, persistSelect);
        // A superseding file load hands restoration to the reload; preferences
        // are completed only by the choice that actually executes.
        var loadChanged = persist.IndexOf("CurrentSubtitleSidecarGeneration() != sidecarGeneration", persistPrefetch, StringComparison.Ordinal);
        var handOff = persist.IndexOf("transportReloadScheduled = true;", loadChanged, StringComparison.Ordinal);
        Assert.InRange(handOff, loadChanged, persistSelect);
        Assert.DoesNotContain("return;", persist[loadChanged..persistSelect], StringComparison.Ordinal);
        Assert.True(persist.IndexOf("await CompleteExecutedSubtitleSelectionAsync(choice, track);", persistSelect, StringComparison.Ordinal) > persistSelect);
        var lifecycle = File.ReadAllText(Path.Combine(FindRepositoryRoot(), "src", "SiloPlayer", "Services", "PlayerService.SubtitleSelection.cs"));
        Assert.Contains("Interlocked.CompareExchange(ref owner.PreferenceClaimed, 1, 0)", lifecycle);
        Assert.Contains("Volatile.Write(ref owner.PreferenceClaimed, 0)", lifecycle);
        Assert.Contains("ReferenceEquals(owner, Volatile.Read(ref _subtitleSelectionOperation))", lifecycle);
        Assert.Contains("SaveExecutedSubtitlePreferenceAsync(owner.PreferenceOwner, applied)", lifecycle);
        Assert.DoesNotContain("CreateLinkedTokenSource(owner.Token", lifecycle);
        Assert.Contains("await _subtitlePreferenceSaveGate.WaitAsync(owner.Token)", source);
        Assert.Contains("ProtocolVersion >= 3 ? track.NativeTitle : track.Label", source);
        Assert.DoesNotContain("using var subtitleChoice", persist);
        var byIndex = source[source.IndexOf("private async Task<bool> SelectSubtitleByServerIndexAsync(", StringComparison.Ordinal)..];
        var byIndexPrefetch = byIndex.IndexOf("await PrefetchSubtitleSidecarForSelectionAsync(track, CurrentSelection);", StringComparison.Ordinal);
        Assert.True(byIndexPrefetch >= 0, "Load-time selection must download for its current owner before native selection.");
        var byIndexSelect = byIndex.IndexOf("SelectSubtitleTrackForOwner(track, CurrentSelection)", byIndexPrefetch, StringComparison.Ordinal);
        // The stale-owner guard now also reconciles timing-only retirement.
        // It must still return before any native selection, not fall through.
        var byIndexCurrentCheck = byIndex.IndexOf("if (!CurrentSelection())", byIndexPrefetch, StringComparison.Ordinal);
        var byIndexReadFailure = byIndex.IndexOf("if (IsSubtitleReadFailure(readOutcome) || readOutcome == SubtitlePrefetchOutcome.Retired)", byIndexPrefetch, StringComparison.Ordinal);
        Assert.InRange(byIndexCurrentCheck, byIndexPrefetch, byIndexSelect);
        Assert.InRange(byIndexReadFailure, byIndexCurrentCheck, byIndexSelect);
        var retiredSelection = byIndex[byIndexCurrentCheck..byIndexReadFailure].Replace("\r", "");
        Assert.Contains("if (CurrentSelectionOwner() &&", retiredSelection);
        Assert.Contains("RestoreExecutedSubtitleSelection(reapply: false, currentSelection: CurrentSelectionOwner)", retiredSelection);
        Assert.Contains("ShowSubtitleReadFailure(SubtitlePrefetchOutcome.Error);", retiredSelection);
        Assert.EndsWith("return false;\n                }", retiredSelection.TrimEnd());
        Assert.Contains("CurrentSubtitleSidecarGeneration() == sidecarGeneration", byIndex);
        Assert.Contains("Volatile.Read(ref _loadedMediaInitGeneration) == loadedMediaGeneration", byIndex);
    }

    private static void AssertPrefetchedThenCurrentBeforeSelection(string method, string currentCheck)
    {
        var select = method.IndexOf("SelectSubtitleTrackForOwner(track,", StringComparison.Ordinal);
        var prefetch = method.LastIndexOf("await PrefetchSubtitleSidecarForSelectionAsync(track, CurrentReadChoice);", select, StringComparison.Ordinal);
        var captured = method.LastIndexOf("var sidecarGeneration = CurrentSubtitleSidecarGeneration();", prefetch, StringComparison.Ordinal);
        var current = method.IndexOf(currentCheck, prefetch, StringComparison.Ordinal);
        var loadCurrent = method.IndexOf("CurrentSubtitleSidecarGeneration() != sidecarGeneration", prefetch, StringComparison.Ordinal);
        // A superseded file load (same session and index) must not select either.
        Assert.True(captured >= 0 && captured < prefetch && prefetch < current && current < select && prefetch < loadCurrent && loadCurrent < select);
    }
}
