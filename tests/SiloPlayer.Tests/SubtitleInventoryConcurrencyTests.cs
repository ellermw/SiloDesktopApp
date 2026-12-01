using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Playback;
using SiloPlayer.Core.Services;

namespace SiloPlayer.Tests;

public sealed class SubtitleInventoryConcurrencyTests
{
    [Fact]
    public void OpenNativeMenuRechecksRoutesWhenTracksOrCachedSidecarsBecomeAvailable()
    {
        // The WinUI menu isn't constructed in this suite. Guard the path from
        // an initially empty native inventory to enabled rows on a later tick.
        var menu = Read("SiloPlayer", "PlayerService.NativeSubtitles.cs");
        var availability = Between(menu, "bool RefreshAvailability()", "RefreshAvailability();");
        var gate = availability.IndexOf("nextInventory != previousInventory", StringComparison.Ordinal);
        var scan = availability.IndexOf("GetEmbeddedSubtitleTracks()", StringComparison.Ordinal);
        var caches = availability.IndexOf("CachedSubtitleSidecarIndices()", StringComparison.Ordinal);
        Assert.True(gate >= 0 && scan > gate && caches > scan);
        Assert.Contains("CanUseNativeEmbeddedSubtitleTrack()", availability[..gate]);
        Assert.Contains("owner.Mpv.TrackListRevision", availability[..gate]);
        Assert.Contains("nativeAvailable.Contains(track) || sidecarIndices.Contains(track.Index)", availability[caches..]);
        Assert.Contains("availableTracks.Add(track) : availableTracks.Remove(track)", availability[caches..]);

        var refresh = Between(menu, "void Refresh()", "void Closed(");
        var recheck = refresh.IndexOf("availabilityChanged = RefreshAvailability()", StringComparison.Ordinal);
        var changed = refresh.IndexOf("if (availabilityChanged || nextState != choiceState)", StringComparison.Ordinal);
        Assert.True(recheck >= 0 && changed > recheck);
        Assert.Contains("UpdateChoices(Choices(choiceState))", refresh[changed..]);
        Assert.Contains("timer.Tick += (_, _) => Refresh();", menu);
        Assert.Contains("IsEnabled: available", menu);

        var mpv = File.ReadAllText(Path.Combine(TestRepository.Root, "src", "SiloPlayer.Player", "MpvPlayer.cs"));
        Assert.Contains("UD_TRACK_LIST, \"track-list\", MPV_FORMAT_NONE", mpv);
        foreach (var caseLabel in new[] { "case UD_TRACK_LIST:", "case MPV_EVENT_FILE_LOADED:" })
            Assert.Contains("Interlocked.Increment(ref _trackListRevision);", Between(mpv, caseLabel, "break;"));
    }

    [Fact]
    public void CaptureCycleAndAutoReadNativeInventoryOnceNotOncePerRow()
    {
        // PlayerService requires WinUI/libmpv. Guard the call graph here: one
        // snapshot per operation, and no native/URL reads in either row resolver.
        var service = Read("SiloPlayer", "PlayerService.cs");
        var cast = Read("SiloPlayer", "PlayerService.SiloCast.cs");
        var capture = Between(cast,
            "public JsonObject CaptureSiloCastState()", "public async Task ApplySiloCastControlAsync(");
        var cachedRows = Between(cast, "private JsonArray CaptureCastSubtitleRows(", "public JsonObject CaptureSiloCastState()");
        var snapshot = Between(service, "private SubtitleRouteSnapshot CaptureSubtitleSelectionRoutes(",
            "internal sealed record SubtitleMenuSnapshot(");
        var route = Between(service, "private static bool HasSubtitleSelectionRoute(",
            "private void CommitExecutedSubtitleSelection(");
        var resolve = Between(service, "private static int ResolveNativeEmbeddedSidFromSnapshot(",
            "private void SendTitleToOsc()");
        Assert.Equal(1, Count(cachedRows, "CaptureSubtitleSelectionRoutes("));
        Assert.Contains("inventory.Where(track => HasSubtitleSelectionRoute(track, routes))", cachedRows);
        Assert.Contains("NativeSubtitleInventoryMatches(inventory, cached.Inventory)", cachedRows);
        Assert.DoesNotContain("CaptureSubtitleSelectionRoutes(", capture);
        foreach (var call in new[] { "GetEmbeddedSubtitleTracks(", "HasFfmpegTrackIndices(", "HasContainerTrackIds(", "GetSubtitleUrls(" })
        {
            Assert.Equal(1, Count(snapshot, call));
            Assert.DoesNotContain(call, route);
            Assert.DoesNotContain(call, resolve);
            Assert.DoesNotContain(call, capture);
            Assert.DoesNotContain(call, cachedRows);
        }
        var cycle = Between(service, "private void CycleSubtitle(bool forward)", "private sealed record SubtitleRouteSnapshot(");
        Assert.Equal(1, Count(cycle, "CaptureSubtitleSelectionRoutes("));
        Assert.Contains("ResolveNativeEmbeddedSidFromSnapshot(track, routes)", cycle);
        Assert.DoesNotContain("ResolveNativeEmbeddedSid(track)", cycle);
        var auto = Between(service, "private async Task InitializeLoadedMediaAsync(", "private bool IsLoadedMediaInitializationCurrent(");
        Assert.Equal(1, Count(auto, "CaptureSubtitleSelectionRoutes("));
        Assert.Contains("HasSubtitleSelectionRoute(t, routes)", auto);
    }

    [Fact]
    public void EveryNativeSubtitleAddUsesTheSameOuterGate()
    {
        var service = Read("SiloPlayer", "PlayerService.cs");
        var sync = Read("SiloPlayer", "PlayerService.SubtitleSync.cs");
        Assert.Equal(2, Count(service, ".AddSubtitle("));
        Assert.Equal(1, Count(sync, ".AddSubtitle("));
        var sidecar = Between(service, "private bool SelectSubtitleSidecar(", "private long CurrentSubtitleSidecarGeneration()");
        var live = Between(service, "private void ApplySubtitleTranslationCues(", "private void ApplySubtitleTranslationCompleted(");
        var corrected = Between(sync, "private async Task ReloadCorrectedSubtitleAsync(", "private void SendSubtitleSyncState()");
        foreach (var (method, innerGate) in new[] { (sidecar, "_subtitleTrackStateLock"), (live, "_liveSubtitleLock"), (corrected, "_subtitleSyncGate") })
        {
            var addGate = method.IndexOf("lock (_subtitleAddGate)", StringComparison.Ordinal);
            var inner = method.IndexOf($"lock ({innerGate})", StringComparison.Ordinal);
            var add = method.IndexOf(".AddSubtitle(", StringComparison.Ordinal);
            Assert.True(addGate >= 0 && inner > addGate && add > inner);
        }
        // Corrected-cue workers can be invoked synchronously inside the sync gate.
        var yieldPoint = corrected.IndexOf("await Task.Yield();", StringComparison.Ordinal);
        Assert.True(yieldPoint >= 0 && yieldPoint < corrected.IndexOf("lock (_subtitleAddGate)", StringComparison.Ordinal));
    }

    [Fact]
    public void RefreshAndPresentationShareTheManagersSelectionGate()
    {
        var service = Read("SiloPlayer", "PlayerService.cs");
        var intent = Read("SiloPlayer.Core", "PlaybackManager.TrackIntent.cs");
        Assert.Contains("SubtitleInventorySyncRoot => _trackIntentGate;", intent);
        // The native entry point now lives in its own partial; the AI-owner
        // entry point must retain the same transaction boundary as well.
        var refresh = Read("SiloPlayer", "PlayerService.SubtitleRefresh.cs");
        var captureGate = refresh.IndexOf("lock (manager.SubtitleInventorySyncRoot)", StringComparison.Ordinal);
        Assert.True(captureGate >= 0 && captureGate < refresh.IndexOf("previousInventory = session.SubtitleUrls;", StringComparison.Ordinal));
        var gate = refresh.IndexOf("lock (manager.SubtitleInventorySyncRoot)", captureGate + 1, StringComparison.Ordinal);
        Assert.True(gate > captureGate && gate < refresh.IndexOf("retained.Index =", StringComparison.Ordinal));
        Assert.True(gate < refresh.IndexOf("session.SubtitleUrls =", StringComparison.Ordinal));
        var ownedRefresh = Between(service, "internal async Task RefreshSubtitlesAfterAiForOwnerAsync(", "public Func<bool> BeginSubtitleActivationIntent()");
        var ownedGate = ownedRefresh.IndexOf("lock (manager.SubtitleInventorySyncRoot)", StringComparison.Ordinal);
        Assert.True(ownedGate >= 0 && ownedGate < ownedRefresh.IndexOf("var previousInventory =", StringComparison.Ordinal));
        Assert.True(ownedGate < ownedRefresh.IndexOf("retained.Index =", StringComparison.Ordinal));
        Assert.True(ownedGate < ownedRefresh.IndexOf("session.SubtitleUrls =", StringComparison.Ordinal));
        var capture = Between(Read("SiloPlayer", "PlayerService.SiloCast.cs"),
            "public JsonObject CaptureSiloCastState()", "public async Task ApplySiloCastControlAsync(");
        var presentationGate = capture.IndexOf("lock (manager.SubtitleInventorySyncRoot)", StringComparison.Ordinal);
        Assert.True(presentationGate >= 0 && presentationGate < capture.IndexOf("CaptureCastSubtitleRows(mpv, current)", StringComparison.Ordinal));
        var urls = Between(Read("SiloPlayer.Core", "PlaybackManager.cs"),
            "public List<(SubtitleTrackInfo Track, string FullUrl)> GetSubtitleUrls(", "public static bool RequiresSubtitleAccountAuthentication(");
        Assert.Contains("lock (_trackIntentGate)", urls);
    }

    [Fact]
    public void ManualPickRevalidatesTheSessionAndExactRowBeforeChangingPendingState()
    {
        var selection = Between(Read("SiloPlayer", "PlayerService.cs"),
            "private async Task<bool> TrySetSubtitleTrackAndPersistAsync(", "private bool MatchesSubtitlePreference(");
        var locked = selection[selection.IndexOf("lock (_subtitleTrackStateLock)", StringComparison.Ordinal)..];
        var draft = locked.IndexOf("retiredRead = Interlocked.Exchange(ref _subtitleReadOperation, null);", StringComparison.Ordinal);
        Assert.True(draft >= 0);
        var validate = locked[..draft];
        Assert.Contains("lock (manager?.SubtitleInventorySyncRoot ?? _subtitleTrackStateLock)", validate);
        Assert.Contains("!ReferenceEquals(selectionSession, manager?.CurrentSession)", validate);
        Assert.Contains("selectionSession?.SubtitleUrls.Contains(track) != true", validate);
        Assert.Contains("selectedSubtitleIndex = track?.Index ?? -1;", validate);
        Assert.Contains("return false;", validate);
        foreach (var mutation in new[] { "_pendingExplicitInitialSubtitleOwner = null;", "_pendingAutomaticSubtitleSelection = null;",
            "_activeSubtitleServerIndex = selectedSubtitleIndex;", "_pendingSubtitlePreferenceIndex = selectedSubtitleIndex;",
            "_pendingSubtitlePreferenceOwner = preferenceOwner;" })
            Assert.True(locked.IndexOf(mutation, StringComparison.Ordinal) > draft, $"State changed before row validation: {mutation}");
        // Busy text must remain a draft, not displace the applied manager
        // intent. Revalidate under the inventory gate when bytes are ready.
        var prefetch = locked.IndexOf("await PrefetchSubtitleSidecarForSelectionAsync(track, CurrentReadChoice)", StringComparison.Ordinal);
        var commitGate = locked.IndexOf("lock (manager?.SubtitleInventorySyncRoot ?? _subtitleTrackStateLock)", draft, StringComparison.Ordinal);
        var resolve = locked.IndexOf("track = ResolveCurrentSubtitleChoice(track, selectionFileId);", commitGate, StringComparison.Ordinal);
        var record = locked.IndexOf("if (!manager!.TryRecordLocalSubtitleSelection(selectionSession, track))", StringComparison.Ordinal);
        var active = locked.IndexOf("_activeSubtitleServerIndex = selectedSubtitleIndex;", StringComparison.Ordinal);
        Assert.True(prefetch > draft && commitGate > prefetch && resolve > commitGate && record > resolve && active > record);
        Assert.Contains("RetireReadChoice(); ShowSubtitleSelectionUnavailable(); return false;", locked[record..active]);
        Assert.DoesNotContain("manager.RecordLocalSubtitleSelection(", selection);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RetiredClickedRowCannotRecordARemovedOrReusedIndex(bool reuseIndex)
    {
        using var http = new HttpClient();
        var api = new SiloApiClient(http);
        using var auth = new AuthService(api, new(api));
        using var manager = new PlaybackManager(new(api), new(api), auth, api);
        var retained = new SubtitleTrackInfo { Index = 1, TrackId = "retained" };
        var clicked = new SubtitleTrackInfo { Index = 2, TrackId = "clicked" };
        var session = new PlaybackStartResponse { MediaFileId = 42, ProtocolVersion = 3, SubtitleUrls = [retained, clicked] };
        typeof(PlaybackManager).GetProperty("CurrentSession")!.SetValue(manager, session);
        manager.RecordLocalSubtitleSelection(retained.Index, isAutomatic: true);
        var intent = manager.CaptureLocalSubtitleIntent();
        lock (manager.SubtitleInventorySyncRoot)
            session.SubtitleUrls = reuseIndex ? [retained, new() { Index = 2, TrackId = "unrelated" }] : [retained];

        Assert.False(manager.TryRecordLocalSubtitleSelection(session, clicked));
        Assert.Equal(intent, manager.CaptureLocalSubtitleIntent());
        Assert.Equal(retained.Index, manager.SubtitleSelectionForLoad);
        Assert.True(manager.IsSubtitleSelectionAutomatic);
    }

    [Fact]
    public async Task UrlEnumerationHoldsTheInventoryGateUntilEveryRowIsRead()
    {
        using var http = new HttpClient();
        var api = new SiloApiClient(http); api.SetBaseUrl("https://inventory.invalid");
        using var auth = new AuthService(api, new(api));
        using var manager = new PlaybackManager(new(api), new(api), auth, api);
        using var enumerating = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        IEnumerable<SubtitleTrackInfo> Inventory()
        {
            yield return new() { Index = 1, Url = "/first.srt" };
            enumerating.Set();
            if (!release.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException("Inventory reader was not released.");
            yield return new() { Index = 2, Url = "/second.srt" };
        }
        var read = Task.Run(() => manager.GetSubtitleUrls(Inventory()));
        try
        {
            Assert.True(enumerating.Wait(TimeSpan.FromSeconds(5)));
            var entered = Monitor.TryEnter(manager.SubtitleInventorySyncRoot);
            if (entered) Monitor.Exit(manager.SubtitleInventorySyncRoot);
            Assert.False(entered); // A refresh cannot publish half-way through enumeration.
        }
        finally
        {
            release.Set();
            await read.WaitAsync(TimeSpan.FromSeconds(5));
        }
        Assert.Equal(2, (await read).Count);
    }

    [Fact]
    public void AcceptedLegacyDownloadCanRebindButCannotBridgeToAnIdentifiedReplacement()
    {
        using var http = new HttpClient();
        var api = new SiloApiClient(http);
        using var auth = new AuthService(api, new(api));
        using var manager = new PlaybackManager(new(api), new(api), auth, api);
        var track = new SubtitleTrackInfo { Index = 2, Source = "downloaded", Language = "eng", Codec = "srt" };
        var session = new PlaybackStartResponse { MediaFileId = 42, SubtitleUrls = [track] };
        typeof(PlaybackManager).GetProperty("CurrentSession")!.SetValue(manager, session);
        manager.RecordLocalSubtitleSelection(2);
        Assert.Equal(2, manager.SubtitleSelectionForLoad);
        lock (manager.SubtitleInventorySyncRoot) track.Index = 8;
        Assert.Equal(8, manager.SubtitleSelectionForLoad);
        session.SubtitleUrls = [new() { Index = 8, Source = track.Source, Language = track.Language, Codec = track.Codec }];
        // Fully identityless legacy rows retain the PR's strict metadata/index
        // fallback. Acquiring an identity is the boundary that needs a bridge.
        Assert.Equal(8, manager.SubtitleSelectionForLoad);
        Assert.False(manager.IsRetainedSubtitleUnavailable);
        Assert.Same(track, manager.CaptureLocalSubtitleIntent().Track);
        session.SubtitleUrls[0].TrackId = "downloaded:77";
        Assert.Equal(-1, manager.SubtitleSelectionForLoad);
        Assert.True(manager.IsRetainedSubtitleUnavailable);
        Assert.Same(track, manager.CaptureLocalSubtitleIntent().Track);
    }

    private static string Read(string project, string name)
        => File.ReadAllText(Path.Combine(TestRepository.Root, "src", project, "Services", name));

    private static string Between(string source, string first, string next)
    {
        var start = source.IndexOf(first, StringComparison.Ordinal);
        Assert.True(start >= 0, $"Missing {first}");
        var end = source.IndexOf(next, start + first.Length, StringComparison.Ordinal);
        Assert.True(end > start, $"Missing {next}");
        return source[start..end];
    }

    private static int Count(string source, string text) => source.Split(text, StringSplitOptions.None).Length - 1;
}
