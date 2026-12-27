using System.Text.Json;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Models.Playback;
using SiloPlayer.Core.Services;

namespace SiloPlayer.Services;

public partial class PlayerService
{
    private enum SyncCueLoad { NotApplied, Loading, Applied, Failed }

    private sealed class SyncEntry : SubtitleSyncObservation
    {
        public bool TimingObserved;
        public long LastPollOrder;
        public bool Busy, Forbidden, Unsupported, Reading, RefreshPending, WatchOnRead;
        public string? AnnouncedJobId, PendingOutcomeJobId;
        public SyncCueLoad CueLoad;
        public bool TimeoutPending, ReadFailurePending;
        public DateTimeOffset LastReload;
        public SubtitleTiming? LastReloadTiming;
        public SubtitleTiming? LastAppliedTiming;
    }
    private readonly object _subtitleSyncGate = new();
    private readonly Dictionary<string, SyncEntry> _subtitleSyncEntries = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> _subtitleSyncRemovals = new(StringComparer.Ordinal);
    private long _subtitleSyncRemovalOrder;
    private long _subtitleSyncInventoryOrder, _subtitleSyncAcceptedInventory;
    private const int MaxSubtitleSyncPolls = 4;
    private readonly HashSet<SyncEntry> _subtitleSyncPolls = [];
    private long _subtitleSyncPollOrder;
    private CancellationTokenSource? _subtitleSyncCts;
    private ApiRequestContext? _subtitleSyncAuthority;
    private PlaybackAuthorityScope? _subtitleSyncOwner;
    private string? _subtitleSyncSession;
    private int _subtitleSyncFile;
    private SubtitleSyncCapability? _subtitleSyncCapability;
    private bool _subtitleSyncInventoryError;
    private string? _subtitleSyncApplyingKey, _subtitleSyncApplyingJob;
    private (string? Key, string? Job) _subtitleSyncNoticeOwner;
    private SyncNoticeKind? _subtitleSyncShowingResult;
    private long _subtitleSyncNoticeVersion;
    private readonly List<string> _subtitleSyncFiles = [];
    // Worker/CDN reads never carry account headers, including on redirect hops.
    private static readonly HttpClient SubtitleSyncDownloadClient = new(new HttpClientHandler { MaxAutomaticRedirections = 5 })
        { Timeout = TimeSpan.FromSeconds(8) };
    // Integrated requests carry profile proof and must never follow redirects.
    private static readonly HttpClient AuthenticatedSubtitleSyncDownloadClient = new(new HttpClientHandler { AllowAutoRedirect = false })
        { Timeout = TimeSpan.FromSeconds(8) };

    private bool SyncCurrent(CancellationToken ct) => !ct.IsCancellationRequested && !_closing &&
        _subtitleSyncOwner is { } owner && ReferenceEquals(owner, _activeAuthority) &&
        _subtitleSyncAuthority is { } authority && owner.ApiClient.IsCurrentContext(authority) &&
        _playbackManager?.SessionId == _subtitleSyncSession && ActiveMediaFileId == _subtitleSyncFile;

    private void StopSubtitleSync()
    {
        CancelSubtitleSelectionRead();
        lock (_subtitleSyncGate)
        {
            _subtitleSyncCts?.Cancel(); _subtitleSyncCts?.Dispose(); _subtitleSyncCts = null;
            _subtitleSyncSession = null; _subtitleSyncAuthority = null; _subtitleSyncOwner = null; _subtitleSyncCapability = null;
            _subtitleSyncInventoryError = false;
            _subtitleSyncApplyingKey = _subtitleSyncApplyingJob = null;
            _subtitleSyncNoticeOwner = default;
            _subtitleSyncShowingResult = null;
            _subtitleSyncEntries.Clear();
            _subtitleSyncRemovals.Clear();
            _subtitleSyncRemovalOrder = 0;
            _subtitleSyncPolls.Clear();
            _subtitleSyncPollOrder = 0;
            // Prefetched sidecars are deleted below with the other files; a pending
            // prefetch must not register a file after this cleanup.
            lock (_subtitleTrackStateLock)
            {
                _prefetchedSubtitleFiles.Clear();
                foreach (var ready in _prefetchedSubtitleSids.Values)
                    if (ready.FileGeneration == Volatile.Read(ref _fileLoadGeneration)) _mpv?.RemoveSubtitle(ready.Sid);
                _prefetchedSubtitleSids.Clear();
                _preparedSubtitleReload = null;
                _subtitleSidecarGeneration++;
            }
            foreach (var file in _subtitleSyncFiles) { try { File.Delete(file); } catch { } }
            _subtitleSyncFiles.Clear();
            _mpv?.SendScriptMessage("osc-subtitle-sync-notice", "{}");
            _mpv?.SendScriptMessage("osc-set-subtitle-sync", "[]");
        }
    }

    private void EnsureSubtitleSync()
    {
        lock (_subtitleSyncGate)
        {
            if (_playbackManager?.SessionId is not { } session || ActiveMediaFileId is not > 0) return;
            if (_subtitleSyncSession == session && _subtitleSyncFile == ActiveMediaFileId && _subtitleSyncCts != null)
            {
                foreach (var key in (_playbackManager.CurrentSession?.SubtitleUrls ?? []).Select(SubtitleSyncPolicy.Key)
                    .Where(key => key != null && !_subtitleSyncEntries.ContainsKey(key)).Distinct().ToArray())
                    _ = ReadSubtitleSyncAsync(key!, _subtitleSyncCts.Token);
                return;
            }
            StopSubtitleSync();
            _subtitleSyncSession = session; _subtitleSyncFile = ActiveMediaFileId.Value;
            _subtitleSyncOwner = _activeAuthority;
            _subtitleSyncAuthority = _subtitleSyncOwner.ApiClient.CaptureContext();
            _subtitleSyncCts = new();
            _ = RunSubtitleSyncAsync(_subtitleSyncCts.Token);
        }
    }

    private async Task RunSubtitleSyncAsync(CancellationToken ct)
    {
        try
        {
            // Realtime can establish a job before either startup request finishes.
            _ = ReloadSubtitleSyncInventoryAsync(ct);
            while (SyncCurrent(ct))
            {
                await Task.Delay(SubtitleSyncPolicy.PollInterval, ct);
                PollSubtitleSync(DateTimeOffset.UtcNow, ct);
            }
        }
        catch (OperationCanceledException) { }
        catch { /* Capability/list failure is exposed as Reload in the menu. */ }
    }

    private void PollSubtitleSync(DateTimeOffset now, CancellationToken ct)
    {
        lock (_subtitleSyncGate)
        {
            if (!SyncCurrent(ct)) return;
            foreach (var entry in _subtitleSyncEntries.Values)
                if (entry.TryExpire(now) && entry.WatchedJobId == entry.State.Sync?.Id)
                    entry.TimeoutPending = true;
            ShowNextSubtitleSyncNotice();

            // Snapshot the budget too: even synchronous replies must not cause a burst.
            // Alternate priority and oldest-first slots so a busy track can't starve others.
            var slots = MaxSubtitleSyncPolls - _subtitleSyncPolls.Count;
            var beforeTick = _subtitleSyncPollOrder;
            var active = _playbackManager?.CurrentSession?.SubtitleUrls.FirstOrDefault(t => t.Index == _activeSubtitleServerIndex);
            var activeKey = active == null ? null : SubtitleSyncPolicy.Key(active);
            int Priority(SyncEntry e) => e.State.Key == activeKey ? 0 : e.WatchedJobId == e.State.Sync?.Id ? 1 : 2;
            // Reserve per waiting job, including temporarily fresh pushes but not suspended reads.
            int Waiting(int priority) => _subtitleSyncEntries.Values.Count(e => Priority(e) == priority && !e.Reading && e.AwaitingPoll);
            var reserveActive = Waiting(0);
            var reserveWatched = Waiting(1);
            for (var i = 0; i < slots; i++)
            {
                var remaining = slots - i;
                var reserved = reserveActive + reserveWatched;
                var prioritize = _subtitleSyncPollOrder % 2 == 0;
                var next = _subtitleSyncEntries.Values
                    .Where(e => e.LastPollOrder <= beforeTick && !e.Reading && e.CanPoll(now))
                    .Where(e => remaining > reserved || Priority(e) == 0 ||
                        (Priority(e) == 1 && remaining > reserveActive))
                    .MinBy(e => (prioritize ? Priority(e) : 0, e.LastPollOrder));
                if (next == null || !next.TryBeginPoll(now)) break;
                if (Priority(next) == 0) reserveActive--;
                if (Priority(next) == 1) reserveWatched--;
                next.LastPollOrder = ++_subtitleSyncPollOrder;
                _ = ReadSubtitleSyncAsync(next.State.Key, ct, automatic: true);
            }
            SendSubtitleSyncState();
        }
    }

    private void RemoveSubtitleSyncEntry(SyncEntry entry)
    {
        // A delayed inventory must also see changes that left no live entry.
        _subtitleSyncRemovals[entry.State.Key] = ++_subtitleSyncRemovalOrder;
        _subtitleSyncEntries.Remove(entry.State.Key);
        ClearSubtitleSyncNotice(entry.State);
    }

    private async Task ReloadSubtitleSyncInventoryAsync(CancellationToken ct)
    {
        var scope = _subtitleSyncOwner;
        if (scope == null || !SyncCurrent(ct) || _subtitleSyncAuthority is not { } authority) return;
        var api = new SubtitleSyncApi(scope.ApiClient);
        Dictionary<string, long> revisions;
        long removalOrder, inventoryOrder;
        lock (_subtitleSyncGate)
        {
            inventoryOrder = ++_subtitleSyncInventoryOrder;
            removalOrder = _subtitleSyncRemovalOrder;
            revisions = _subtitleSyncEntries.ToDictionary(pair => pair.Key, pair => pair.Value.Revision);
        }
        try
        {
            var capabilityTask = ReadCapabilityAsync();
            var inventoryTask = api.GetInventoryAsync(authority, _subtitleSyncFile, ct);
            await Task.WhenAll(capabilityTask, inventoryTask);
            var capability = await capabilityTask;
            var inventory = await inventoryTask;
            lock (_subtitleSyncGate)
            {
                if (!SyncCurrent(ct) || inventoryOrder < _subtitleSyncAcceptedInventory) return;
                _subtitleSyncAcceptedInventory = inventoryOrder;
                _subtitleSyncCapability = capability;
                _subtitleSyncInventoryError = false;
                foreach (var state in inventory.Subtitles)
                {
                    if (state.MediaFileId != _subtitleSyncFile || !SubtitleSyncPolicy.IsKey(state.Key)) continue;
                    if (_subtitleSyncRemovals.GetValueOrDefault(state.Key) > removalOrder) continue;
                    if (_subtitleSyncEntries.TryGetValue(state.Key, out var existing) &&
                        (!revisions.TryGetValue(state.Key, out var revision) || existing.Revision != revision)) continue;
                    ApplySubtitleSyncState(state, ct);
                }
                foreach (var pair in _subtitleSyncEntries.ToArray())
                    if (_subtitleSyncRemovals.GetValueOrDefault(pair.Key) <= removalOrder &&
                        !inventory.Subtitles.Any(state => state.Key == pair.Key) && revisions.TryGetValue(pair.Key, out var revision) && revision == pair.Value.Revision)
                    {
                        pair.Value.Revision++; pair.Value.RefreshPending = false;
                        RemoveSubtitleSyncEntry(pair.Value);
                    }
                SendSubtitleSyncState();
            }
        }
        catch (OperationCanceledException) { }
        catch
        {
            lock (_subtitleSyncGate)
                if (SyncCurrent(ct) && inventoryOrder >= _subtitleSyncAcceptedInventory)
                { _subtitleSyncInventoryError = true; SendSubtitleSyncState(); }
        }
        async Task<SubtitleSyncCapability?> ReadCapabilityAsync()
        {
            try { return await api.GetCapabilityAsync(authority, ct); }
            catch (OperationCanceledException) { throw; }
            catch { return null; }
        }
    }

    private async Task ReadSubtitleSyncAsync(string key, CancellationToken ct, bool watch = false, bool automatic = false)
    {
        var scope = _subtitleSyncOwner;
        if (scope == null || !SyncCurrent(ct) || _subtitleSyncAuthority is not { } authority) return;
        SyncEntry entry;
        long sentRevision, pollGeneration;
        lock (_subtitleSyncGate)
        {
            if (!_subtitleSyncEntries.TryGetValue(key, out entry!))
                _subtitleSyncEntries[key] = entry = new() { State = new() { Key = key, MediaFileId = _subtitleSyncFile } };
            entry.WatchOnRead |= watch;
            if (entry.Reading) { if (!automatic) entry.RefreshPending = true; return; }
            entry.Reading = true;
            entry.RefreshPending = false;
            sentRevision = entry.Revision;
            pollGeneration = entry.PollGeneration;
            if (automatic) _subtitleSyncPolls.Add(entry);
        }
        bool WithinDeadline() => !automatic || (entry.PollGeneration == pollGeneration && !entry.TimedOut &&
            DateTimeOffset.UtcNow - entry.Started < SubtitleSyncPolicy.PollLifetime);
        bool CurrentRead()
        {
            if (!SyncCurrent(ct) || !WithinDeadline() || !ReferenceEquals(_subtitleSyncEntries.GetValueOrDefault(key), entry)) return false;
            if (SubtitleSyncPolicy.CanApplyObservation(sentRevision, entry.Revision)) return true;
            // Only an independent refresh (e.g. timing changed) is owed
            // another read. A superseded poll never queues its own retry.
            if (!automatic) entry.RefreshPending = true;
            return false;
        }
        try
        {
            var result = await new SubtitleSyncApi(scope.ApiClient).GetAsync(authority, _subtitleSyncFile, key, ct);
            lock (_subtitleSyncGate)
            {
                if (!CurrentRead()) return;
                if (entry.WatchOnRead && result.Body.Subtitle.Sync != null) entry.WatchedJobId = result.Body.Subtitle.Sync.Id;
                entry.WatchOnRead = false;
                ApplySubtitleSyncState(result.Body.Subtitle, ct);
            }
        }
        catch (OperationCanceledException) { }
        catch (ApiException ex) when (ex.StatusCode == 404)
        {
            lock (_subtitleSyncGate)
            {
                if (!CurrentRead()) return;
                RemoveSubtitleSyncEntry(entry);
            }
        }
        catch
        {
            lock (_subtitleSyncGate)
            {
                if (!SyncCurrent(ct) || !WithinDeadline() || !entry.TryFailRead(_subtitleSyncEntries.GetValueOrDefault(key), sentRevision)) return;
                if (entry.WatchedJobId != null && entry.WatchedJobId == entry.State.Sync?.Id)
                {
                    entry.ReadFailurePending = true;
                    ShowNextSubtitleSyncNotice();
                }
            }
        }
        finally
        {
            lock (_subtitleSyncGate)
            {
                if (automatic) _subtitleSyncPolls.Remove(entry);
                entry.Reading = false;
                if (SyncCurrent(ct))
                {
                    SendSubtitleSyncState();
                    if (entry.RefreshPending && ReferenceEquals(_subtitleSyncEntries.GetValueOrDefault(key), entry))
                        _ = ReadSubtitleSyncAsync(key, ct);
                }
            }
        }
    }

    private void ApplySubtitleSyncState(SubtitleSyncState state, CancellationToken ct, bool fromPush = false)
    {
        if (!SyncCurrent(ct) || state.MediaFileId != _subtitleSyncFile || !SubtitleSyncPolicy.IsKey(state.Key)) return;
        _subtitleSyncEntries.TryGetValue(state.Key, out var entry);
        entry ??= new();
        // Per-key reads create placeholders before inventory arrives. Their
        // default timing is not an observation of the already applied cues.
        var previous = entry.State;
        var changed = entry.TimingObserved && previous.Timing != state.Timing;
        if (entry.Observe(state, fromPush) != SubtitleSyncUpdate.Applied) return;
        var superseded = state.Sync is { Status: "synced" } completed && completed.Result != state.Timing;
        if (previous.Sync?.Id != state.Sync?.Id || superseded)
        {
            entry.PendingOutcomeJobId = null;
            entry.CueLoad = SyncCueLoad.NotApplied;
            entry.TimeoutPending = false;
            entry.ReadFailurePending = false;
            ClearSubtitleSyncNotice(previous);
        }
        if (!entry.PollStopped) entry.ReadFailurePending = false;
        entry.TimingObserved = true;
        _subtitleSyncEntries[state.Key] = entry;
        if (changed) InvalidateSubtitleTimingCache(state.Key);
        var job = state.Sync;
        var watched = job != null && job.Id == entry.WatchedJobId;
        if (watched && SubtitleSyncPolicy.InProgress(job) && !entry.PollStopped)
            SendSubtitleSyncNotice(state, SyncText("web.subtitles.syncNotice.trackSyncing", "Syncing {name} subtitles", SyncTrackName(state)),
                SubtitleSyncPolicy.Phase(job!), "progress", SubtitleSyncPolicy.ProgressPercent(job!));
        else if (watched && !superseded && job is { Status: "synced" or "already_synced" or "no_match" or "failed" } &&
            entry.AnnouncedJobId != job.Id && entry.PendingOutcomeJobId != job.Id)
        {
            entry.PendingOutcomeJobId = job.Id;
            if (job.Status == "synced" && IsActiveSyncKey(state.Key))
            {
                entry.CueLoad = SyncCueLoad.Loading;
                SendSubtitleSyncNotice(state, AppStrings.Get("web.subtitles.syncNotice.applying", fallback: "Applying new timing…"), "", "progress", 100, SyncNoticeKind.Applying);
                _ = FinishSubtitleApplyingAfterBoundAsync(entry, state, ct);
                _ = ReloadCorrectedSubtitleAsync(entry, ct, own: true);
            }
            else ShowNextSubtitleSyncNotice();
        }
        if (changed && IsActiveSyncKey(state.Key) && (superseded || !watched || job?.Status != "synced"))
            _ = ReloadCorrectedSubtitleAsync(entry, ct, own: false);
        SendSubtitleSyncState();
    }

    // Called under the sync gate, before a changed timing can be carried into
    // another load. Keep the active SID visible until its replacement is
    // ready, but mark it stale so switching back cannot reuse its old timing.
    // Retire inactive SIDs immediately.
    private void InvalidateSubtitleTimingCache(string key)
    {
        lock (_subtitleTrackStateLock)
        {
            var indices = (_playbackManager?.CurrentSession?.SubtitleUrls ?? [])
                .Where(track => SubtitleSyncPolicy.Key(track) == key).Select(track => track.Index).ToHashSet();
            if (_preparedSubtitleReload is { } prepared &&
                (prepared.SyncKey == key || indices.Contains(prepared.Index)))
                _preparedSubtitleReload = null;
            foreach (var index in indices)
            {
                if (_prefetchedSubtitleFiles.Remove(index, out var path))
                {
                    _subtitleSyncFiles.Remove(path);
                    try { File.Delete(path); } catch { }
                }
                if (_prefetchedSubtitleSids.Remove(index, out var ready) &&
                    ready.FileGeneration == Volatile.Read(ref _fileLoadGeneration)) _mpv?.RemoveSubtitle(ready.Sid);
                if (_loadedExternalSubtitleSids.ContainsKey(index)) _staleExternalSubtitleIndices.Add(index);
                if (index != _activeSubtitleServerIndex && _loadedExternalSubtitleSids.Remove(index, out var sid) &&
                    _mpv != null && (int)Math.Round(_mpv.GetPropertyDouble("sid")) != sid)
                    _mpv.RemoveSubtitle(sid);
            }
            // A pre-change read must not register old bytes after invalidation.
            _subtitleSidecarGeneration++;
        }
    }

    private bool IsActiveSyncKey(string key) => _playbackManager?.CurrentSession?.SubtitleUrls?
        .Any(track => track.Index == _activeSubtitleServerIndex && SubtitleSyncPolicy.Key(track) == key) == true;

    private async Task SubtitleSyncActionAsync(string key, string action)
    {
        EnsureSubtitleSync();
        var scope = _subtitleSyncOwner;
        if (scope == null || _subtitleSyncCts is not { } owner || _subtitleSyncAuthority is not { } authority) return;
        var ct = owner.Token;
        if (action is "reload" or "refresh")
        {
            lock (_subtitleSyncGate)
                foreach (var entry in _subtitleSyncEntries.Values) { entry.Error = null; entry.RestartPolling(DateTimeOffset.UtcNow); entry.LastReloadTiming = null; }
            await ReloadSubtitleSyncInventoryAsync(ct);
            SyncEntry? active;
            lock (_subtitleSyncGate) active = _subtitleSyncEntries.Values.FirstOrDefault(entry => IsActiveSyncKey(entry.State.Key));
            if (action == "reload" && active != null) await ReloadCorrectedSubtitleAsync(active, ct, own: false);
            return;
        }
        SyncEntry target;
        long sentRevision;
        lock (_subtitleSyncGate)
        {
            if (!SyncCurrent(ct) || !_subtitleSyncEntries.TryGetValue(key, out target!) || target.Busy || target.Forbidden ||
                SubtitleSyncPolicy.InProgress(target.State.Sync) || !IsActiveSyncKey(key)) return;
            if (action == "sync" && (target.Unsupported || _subtitleSyncCapability?.State != "available" ||
                (target.State.Source == "external" && !_subtitleSyncCapability.External))) return;
            if (action == "reset" && target.State.Timing.IsIdentity) return;
            target.Busy = true; target.Error = null; target.Revision++; SendSubtitleSyncState();
            sentRevision = target.Revision;
        }
        try
        {
            var api = new SubtitleSyncApi(scope.ApiClient);
            SubtitleSyncState state;
            if (action == "reset")
            {
                var current = await api.GetAsync(authority, _subtitleSyncFile, key, ct);
                if (!SyncCurrent(ct)) return;
                lock (_subtitleSyncGate) sentRevision = target.Revision;
                state = (await api.ResetAsync(authority, _subtitleSyncFile, key, current.ETag ?? "", ct)).Body.Subtitle;
            }
            else state = (await api.StartAsync(authority, _subtitleSyncFile, key, ct)).Subtitle;
            lock (_subtitleSyncGate)
            {
                if (!SyncCurrent(ct)) return;
                if (!_subtitleSyncEntries.TryGetValue(key, out var observedEntry) || !ReferenceEquals(observedEntry, target)) return;
                if (action == "sync")
                {
                    target.WatchedJobId = state.Sync?.Id;
                    // A terminal push can beat the 202 response. Observe that
                    // already-newer state now that this viewer owns the notice.
                    if (!SubtitleSyncPolicy.CanApplyObservation(sentRevision, target.Revision) ||
                        (state.Sync != null && target.State.Sync?.Id == state.Sync.Id && !SubtitleSyncPolicy.AcceptJob(target.State.Sync, state.Sync))) state = target.State;
                }
                else if (!SubtitleSyncPolicy.CanApplyObservation(sentRevision, target.Revision)) return;
                ApplySubtitleSyncState(state, ct);
            }
        }
        catch (OperationCanceledException) { }
        catch (ApiException ex)
        {
            lock (_subtitleSyncGate)
            {
                if (!SyncCurrent(ct)) return;
                if (ex.StatusCode == 403) target.Forbidden = true;
                else if (ex.StatusCode == 422) { target.Unsupported = true; target.Error = AppStrings.Get("web.subtitles.sync.error.unsupportedFormat", fallback: "This format can't be synced."); }
                else target.Error = ex.StatusCode == 412 ? AppStrings.Get("web.subtitles.sync.error.changed", fallback: "The subtitle changed. Try again.") : "Couldn't update subtitle timing. Try again.";
            }
        }
        catch { lock (_subtitleSyncGate) if (SyncCurrent(ct)) target.Error = "Couldn't update subtitle timing. Try again."; }
        finally { lock (_subtitleSyncGate) { target.Busy = false; if (SyncCurrent(ct)) SendSubtitleSyncState(); } }
    }

    private void ApplySubtitleSyncEvent(JsonElement payload, bool timingChanged)
    {
        if (_subtitleSyncCts is not { } owner) return;
        var ct = owner.Token;
        var key = TryGetPayloadString(payload, "sync_key");
        if (!SyncCurrent(ct) || key == null || !SubtitleSyncPolicy.IsKey(key) ||
            TryGetPayloadString(payload, "session_id") != _subtitleSyncSession ||
            !TryGetPayloadInt(payload, "file_id", out var file) || file != _subtitleSyncFile) return;
        lock (_subtitleSyncGate)
        {
            if (!_subtitleSyncEntries.TryGetValue(key, out var entry))
            { _ = ReadSubtitleSyncAsync(key, ct); return; }
            if (timingChanged) { entry.LastPush = DateTimeOffset.UtcNow; entry.Revision++; _ = ReadSubtitleSyncAsync(key, ct); return; }
            var options = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
                NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.AllowReadingFromString };
            try
            {
                var next = new SubtitleSyncState { Key = key, MediaFileId = file, Source = entry.State.Source,
                    Language = entry.State.Language, Format = entry.State.Format, Label = entry.State.Label,
                    StoredSubtitleId = entry.State.StoredSubtitleId,
                    Timing = payload.GetProperty("timing").Deserialize<SubtitleTiming>(options) ?? entry.State.Timing,
                    Sync = payload.TryGetProperty("job", out var job) ? job.Deserialize<SubtitleSyncJob>(options) : entry.State.Sync };
                ApplySubtitleSyncState(next, ct, fromPush: true);
            }
            catch (JsonException) { _ = ReadSubtitleSyncAsync(key, ct); }
            catch (KeyNotFoundException) { _ = ReadSubtitleSyncAsync(key, ct); }
        }
    }

    private async Task ReloadCorrectedSubtitleAsync(SyncEntry entry, CancellationToken ct, bool own)
    {
        var state = entry.State;
        var timing = state.Timing;
        var scope = _subtitleSyncOwner;
        if (scope == null || !SyncCurrent(ct) || _subtitleSyncAuthority is not { } authority) return;
        // Result + timing-change events often arrive together. Re-reading a job
        // must not repeatedly attach the same corrected cues.
        if (entry.LastReloadTiming == timing && DateTimeOffset.UtcNow - entry.LastReload < TimeSpan.FromSeconds(5))
        {
            if (own && entry.LastAppliedTiming == timing)
                FinishSubtitleCueLoad(entry, state, SyncCueLoad.Applied);
            return;
        }
        entry.LastReload = DateTimeOffset.UtcNow;
        entry.LastReloadTiming = timing;
        string? path = null;
        try
        {
            var pair = _playbackManager?.GetSubtitleUrls().FirstOrDefault(candidate => SubtitleSyncPolicy.Key(candidate.Track) == state.Key);
            if (pair == null || string.IsNullOrWhiteSpace(pair.Value.FullUrl)) return;
            using var bounded = CancellationTokenSource.CreateLinkedTokenSource(ct);
            bounded.CancelAfter(TimeSpan.FromSeconds(8));
            // Share the selection path's URL authority rule: never add account
            // headers to an advertised worker/CDN URL, even on a cue reload.
            var authenticated = PlaybackManager.RequiresSubtitleAccountAuthentication(authority.BaseUrl, pair.Value.FullUrl);
            using var request = authenticated
                ? scope.ApiClient.CreateAuthenticatedRequest(authority, HttpMethod.Get, pair.Value.FullUrl)
                : new HttpRequestMessage(HttpMethod.Get, pair.Value.FullUrl);
            if (!SyncCurrent(ct) || !scope.ApiClient.IsCurrentContext(authority)) return;
            request.Headers.CacheControl = new() { NoCache = true, NoStore = true };
            // A direct session's cue reload goes through its gateway handler (no redirect is followed there); any other
            // URL keeps the same handler settings as the shared clients. A regular session uses the shared clients as before.
            using var directClient = _playbackManager?.CurrentSession?.DirectTransport is { } directTransport
                ? new HttpClient(directTransport.CreateHandler(authenticated
                    ? new HttpClientHandler { AllowAutoRedirect = false }
                    : new HttpClientHandler { MaxAutomaticRedirections = 5 }), disposeHandler: true) { Timeout = TimeSpan.FromSeconds(8) }
                : null;
            var downloadClient = directClient ?? (authenticated ? AuthenticatedSubtitleSyncDownloadClient : SubtitleSyncDownloadClient);
            using var response = await downloadClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, bounded.Token);
            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentLength > SubtitleSidecarFile.MaxBytes)
                throw new InvalidDataException("Subtitle cues exceed the size limit.");
            using var buffer = new MemoryStream();
            await using (var body = await response.Content.ReadAsStreamAsync(bounded.Token))
            {
                var chunk = new byte[81920];
                int read;
                while ((read = await body.ReadAsync(chunk, bounded.Token)) > 0)
                {
                    if (buffer.Length + read > SubtitleSidecarFile.MaxBytes)
                        throw new InvalidDataException("Subtitle cues exceed the size limit.");
                    buffer.Write(chunk, 0, read);
                }
            }
            var bytes = buffer.ToArray();
            if (bytes.Length == 0) throw new InvalidDataException("Empty subtitle cues.");
            var extension = state.Format.ToLowerInvariant() switch { "ass" => ".ass", "ssa" => ".ssa", "vtt" => ".vtt", _ => ".srt" };
            path = Path.Combine(Path.GetTempPath(), "silo-subtitle-sync-" + Guid.NewGuid().ToString("N") + extension);
            await File.WriteAllBytesAsync(path, bytes, bounded.Token);
            // Notifications may start this worker while holding the sync gate.
            // Even if every I/O await completed synchronously, leave that caller
            // before taking the outer add gate (add -> sync -> track state).
            await Task.Yield();
            lock (_subtitleAddGate)
            lock (_subtitleSyncGate)
            lock (_subtitleTrackStateLock)
            {
                if (!SyncCurrent(ct) || entry.State.Timing != timing || _mpv == null) return;
                if (!IsActiveSyncKey(state.Key))
                {
                    FinishSubtitleCueLoad(entry, state, SyncCueLoad.NotApplied);
                    return;
                }
                var index = pair.Value.Track.Index;
                _loadedExternalSubtitleSids.TryGetValue(index, out var oldSid);
                var mpv = _mpv;
                var session = _playbackManager?.CurrentSession;
                var fileGeneration = Volatile.Read(ref _fileLoadGeneration);
                bool SameFile() => ReferenceEquals(mpv, _mpv) && ReferenceEquals(session, _playbackManager?.CurrentSession) &&
                    fileGeneration == Volatile.Read(ref _fileLoadGeneration);
                var previousSid = (int)Math.Round(mpv.GetPropertyDouble("sid"));
                var previousIds = mpv.GetSubtitleTrackIds().ToHashSet();
                // The inventory delta may include an unrelated native async add.
                // Only this unique, newly generated local path proves our SID.
                var added = mpv.AddSubtitle(path, pair.Value.Track.Label, pair.Value.Track.Language, select: false);
                var ownedIds = mpv.GetSubtitleTrackIds(externalOnly: true, externalFilename: path)
                    .Where(id => !previousIds.Contains(id)).ToArray();
                var newSid = ownedIds.Length == 1 ? ownedIds[0] : 0;
                var loaded = false;
                try
                {
                    if (!added || newSid <= 0 || !SameFile() || !SyncCurrent(ct))
                        throw new InvalidDataException("Corrected subtitle did not load.");
                    mpv.SetSubtitleTrack(newSid);
                    if ((int)Math.Round(mpv.GetPropertyDouble("sid")) != newSid)
                        throw new InvalidDataException("Corrected subtitle did not select.");
                    loaded = true;
                }
                finally
                {
                    if (!loaded && SameFile())
                    {
                        var selectedSid = (int)Math.Round(mpv.GetPropertyDouble("sid"));
                        if (newSid > 0) mpv.RemoveSubtitle(newSid);
                        // A successor's native selection is not ours to undo.
                        if (newSid > 0 && selectedSid == newSid) mpv.SetSubtitleTrack(previousSid);
                    }
                }
                _loadedExternalSubtitleSids[index] = newSid;
                if (oldSid > 0 && oldSid != newSid && previousIds.Contains(oldSid)) _mpv.RemoveSubtitle(oldSid);
                InvalidateSubtitleTimingCache(state.Key);
                _staleExternalSubtitleIndices.Remove(index);
                _prefetchedSubtitleFiles[index] = path;
                _subtitleSyncFiles.Add(path); path = null;
                entry.LastAppliedTiming = timing;
                // The matching timing read can have started before the watched job was known.
                if (!FinishSubtitleCueLoad(entry, entry.State, SyncCueLoad.Applied) && !own &&
                    !(entry.State.Sync is { Trigger: "auto", Status: "synced" } job && job.Result == timing))
                    SendSubtitleSyncNotice(entry.State, AppStrings.Get("web.subtitles.syncNotice.timingUpdated", fallback: "Subtitle timing updated"), "", "info");
            }
        }
        catch (Exception) when (SyncCurrent(ct))
        {
            lock (_subtitleSyncGate)
            {
                if (!SyncCurrent(ct) || entry.State.Timing != timing || entry.State.Sync?.Id != state.Sync?.Id) return;
                entry.Error = "Timing changed, but the new cues couldn't load. Reload to try again.";
                SendSubtitleSyncState();
                FinishSubtitleCueLoad(entry, state, SyncCueLoad.Failed);
            }
        }
        catch { /* Playback ownership changed while a cue download was finishing. */ }
        finally { if (path != null) try { File.Delete(path); } catch { } }
    }

    private void SendSubtitleSyncState()
    {
        lock (_subtitleSyncGate)
        {
            var rows = (_playbackManager?.CurrentSession?.SubtitleUrls ?? []).Select(track =>
            {
                var key = SubtitleSyncPolicy.Key(track);
                _subtitleSyncEntries.TryGetValue(key ?? "", out var entry);
                var running = SubtitleSyncPolicy.InProgress(entry?.State.Sync);
                return new Dictionary<string, object?> { ["index"] = track.Index, ["key"] = key,
                    ["status"] = entry?.Forbidden == true ? AppStrings.Get("web.subtitles.menu.timingForbidden", fallback: "This server doesn't allow changing subtitle timing.") : entry?.Error ??
                        (entry == null ? "" : entry.State.Sync?.Status == "failed" ? SubtitleSyncPolicy.Failure(entry.State.Sync.Failure) :
                            entry.State.Sync?.Status == "no_match" ? AppStrings.Get("web.subtitles.menu.noMatch", fallback: "Doesn't match this video's audio; probably for another release.") :
                            entry.State.Sync == null && entry.State.Timing.IsIdentity && _subtitleSyncCapability?.State == "available"
                                ? AppStrings.Get("web.subtitles.menu.syncHint", fallback: "Matches the timing to the audio for everyone watching.") : SubtitleSyncPolicy.Status(entry.State)),
                    ["sync"] = entry != null && !entry.Forbidden && !entry.Unsupported && _subtitleSyncCapability?.State == "available" &&
                        (entry.State.Source != "external" || _subtitleSyncCapability.External),
                    ["reset"] = entry != null && !entry.Forbidden && !entry.State.Timing.IsIdentity,
                    ["busy"] = entry?.Busy == true || running, ["reload"] = key != null && (_subtitleSyncInventoryError || entry?.Error != null) };
            }).ToArray();
            _mpv?.SendScriptMessage("osc-set-subtitle-sync", JsonSerializer.Serialize(rows));
        }
    }

    // Keep pending work on its live entry so removal or a session change retires it.
    private void ShowNextSubtitleSyncNotice()
    {
        if (_subtitleSyncApplyingKey != null || _subtitleSyncShowingResult != null ||
            _subtitleSyncCts is not { } owner || !SyncCurrent(owner.Token)) return;
        foreach (var entry in _subtitleSyncEntries.Values)
            if (entry.PendingOutcomeJobId is { } id && entry.WatchedJobId == id && entry.State.Sync?.Id == id &&
                entry.CueLoad != SyncCueLoad.Loading)
            {
                SendSubtitleSyncOutcome(entry);
                return;
            }
        foreach (var entry in _subtitleSyncEntries.Values)
        {
            if (!entry.TimeoutPending) continue;
            entry.TimeoutPending = false;
            if (!entry.TimedOut || entry.WatchedJobId != entry.State.Sync?.Id) continue;
            SendSubtitleSyncNotice(entry.State, "Sync is taking longer than expected", "Reload its status to check again.", "warning", kind: SyncNoticeKind.Timeout);
            return;
        }
        foreach (var entry in _subtitleSyncEntries.Values)
        {
            if (!entry.ReadFailurePending) continue;
            entry.ReadFailurePending = false;
            if (!entry.PollStopped || entry.TimedOut || entry.WatchedJobId == null || entry.WatchedJobId != entry.State.Sync?.Id) continue;
            SendSubtitleSyncNotice(entry.State, "Couldn't check sync status", "Reload to try again.", "warning", kind: SyncNoticeKind.ReadFailure);
            return;
        }
    }

    private void SendSubtitleSyncOutcome(SyncEntry entry)
    {
        var state = entry.State;
        void Outcome(string title, string detail, string tone) => SendSubtitleSyncNotice(state, title, detail, tone, kind: SyncNoticeKind.Outcome);
        // useSubtitleSyncFeedback.ts: the track's language name, else its label, else "Subtitles".
        var name = SyncTrackName(state);
        switch (state.Sync?.Status)
        {
            case "synced" when entry.CueLoad == SyncCueLoad.Failed:
                Outcome("Couldn't load the synced subtitles", "Your current subtitles are still showing.", "warning"); break;
            case "synced": Outcome(entry.CueLoad == SyncCueLoad.Applied && IsActiveSyncKey(state.Key) ? AppStrings.Get("web.subtitles.syncNotice.synced", fallback: "Subtitles synced")
                : SyncText("web.subtitles.syncNotice.trackSynced", "{name} subtitles synced", name), SubtitleSyncPolicy.Describe(state.Timing), "success"); break;
            case "already_synced": Outcome(SyncText("web.subtitles.syncNotice.trackAlreadyMatches", "{name} subtitles already match the audio", name), "", "info"); break;
            case "no_match": Outcome(SyncText("web.subtitles.syncNotice.trackNoMatch", "{name} subtitles don't match the audio", name),
                AppStrings.Get("web.subtitles.syncNotice.noMatchDetail", fallback: "They're probably for another release. The timing wasn't changed."), "warning"); break;
            case "failed": Outcome(SyncText("web.subtitles.syncNotice.trackFailed", "Couldn't sync {name} subtitles", name), SubtitleSyncPolicy.Failure(state.Sync.Failure), "warning"); break;
        }
    }

    private static string SyncTrackName(SubtitleSyncState state)
        => state.Language.Length > 0 ? LanguageCodeToName(state.Language)
            : state.Label.Length > 0 ? state.Label
            : AppStrings.Get("web.subtitles.syncNotice.fallbackName", fallback: "Subtitles");

    private static string SyncText(string key, string english, string name)
        => AppStrings.Get(key, new Dictionary<string, object?> { ["name"] = name }, fallback: english.Replace("{name}", name, StringComparison.Ordinal));

    // Cue requests outlive overlay ownership when the viewer switches tracks.
    private bool FinishSubtitleCueLoad(SyncEntry entry, SubtitleSyncState state, SyncCueLoad result)
    {
        if (entry.CueLoad != SyncCueLoad.Loading && result != SyncCueLoad.Applied) return false;
        if (!ReferenceEquals(_subtitleSyncEntries.GetValueOrDefault(state.Key), entry) ||
            entry.PendingOutcomeJobId != state.Sync?.Id ||
            !SubtitleSyncPolicy.ShouldAnnounceAppliedTiming(entry.State, entry.WatchedJobId, entry.PendingOutcomeJobId, state.Timing)) return false;
        entry.CueLoad = result;
        if (_subtitleSyncApplyingKey == state.Key && _subtitleSyncApplyingJob == state.Sync?.Id) SendSubtitleSyncOutcome(entry);
        else ShowNextSubtitleSyncNotice();
        return true;
    }

    private async Task FinishSubtitleApplyingAfterBoundAsync(SyncEntry entry, SubtitleSyncState state, CancellationToken ct)
    {
        try
        {
            await Task.Delay(SubtitleSyncPolicy.ApplyingLifetime, ct);
            lock (_subtitleSyncGate)
                if (SyncCurrent(ct)) FinishSubtitleCueLoad(entry, state, SyncCueLoad.Failed);
        }
        catch (OperationCanceledException) { }
    }

    private void ClearSubtitleSyncNotice(SubtitleSyncState state)
    {
        if (_subtitleSyncNoticeOwner != (state.Key, state.Sync?.Id)) return;
        _subtitleSyncNoticeOwner = default;
        _subtitleSyncShowingResult = null;
        _subtitleSyncNoticeVersion++;
        _subtitleSyncApplyingKey = _subtitleSyncApplyingJob = null;
        _mpv?.SendScriptMessage("osc-subtitle-sync-notice", "{}");
        ShowNextSubtitleSyncNotice();
    }

    private async Task ReleaseSubtitleSyncResultAsync(long version, string tone, CancellationToken ct)
    {
        // Match osc-subtitle-sync-notice's auto-dismiss timer in silo-osc.lua.
        try { await Task.Delay(TimeSpan.FromSeconds(tone == "warning" ? 9 : 6), ct); }
        catch (OperationCanceledException) { return; }
        lock (_subtitleSyncGate)
        {
            if (!SyncCurrent(ct) || version != _subtitleSyncNoticeVersion) return;
            _subtitleSyncShowingResult = null;
            _subtitleSyncNoticeOwner = default;
            ShowNextSubtitleSyncNotice();
        }
    }

    private enum SyncNoticeKind { Update, Applying, Outcome, Timeout, ReadFailure }

    private void SendSubtitleSyncNotice(SubtitleSyncState state, string title, string detail, string tone, int? percent = null,
        SyncNoticeKind kind = SyncNoticeKind.Update)
    {
        // While corrected cues load, unrelated jobs still update their menu rows,
        // but only the applying job (or a new active application) owns the overlay.
        var applying = kind == SyncNoticeKind.Applying;
        if (!applying && _subtitleSyncShowingResult != null) return;
        if (!applying && _subtitleSyncApplyingKey != null &&
            (kind != SyncNoticeKind.Outcome || _subtitleSyncNoticeOwner != (state.Key, state.Sync?.Id))) return;
        if (_mpv == null || _subtitleSyncCts is not { } owner || !SyncCurrent(owner.Token)) return;
        // Applying replaces the OSC timer. Replay the interrupted result for a full interval.
        if (applying && _subtitleSyncShowingResult is { } interrupted && _subtitleSyncNoticeOwner is (string key, string id) &&
            _subtitleSyncEntries.TryGetValue(key, out var previous) && previous.WatchedJobId == id && previous.State.Sync?.Id == id)
        {
            if (interrupted == SyncNoticeKind.Timeout) previous.TimeoutPending = true;
            else if (interrupted == SyncNoticeKind.ReadFailure) previous.ReadFailurePending = true;
            else { previous.PendingOutcomeJobId = id; previous.AnnouncedJobId = null; }
        }
        _subtitleSyncNoticeVersion++;
        _subtitleSyncNoticeOwner = (state.Key, state.Sync?.Id);
        _subtitleSyncApplyingKey = applying ? state.Key : null;
        _subtitleSyncApplyingJob = applying ? state.Sync?.Id : null;
        _mpv.SendScriptMessage("osc-subtitle-sync-notice", JsonSerializer.Serialize(new Dictionary<string, object?>
        { ["title"] = title, ["detail"] = detail, ["tone"] = tone, ["percent"] = percent }));
        if (kind == SyncNoticeKind.Outcome && _subtitleSyncEntries.TryGetValue(state.Key, out var entry))
        {
            entry.AnnouncedJobId = state.Sync?.Id;
            entry.PendingOutcomeJobId = null;
        }
        _subtitleSyncShowingResult = kind is SyncNoticeKind.Outcome or SyncNoticeKind.Timeout or SyncNoticeKind.ReadFailure ? kind : null;
        if (_subtitleSyncShowingResult != null) _ = ReleaseSubtitleSyncResultAsync(_subtitleSyncNoticeVersion, tone, owner.Token);
    }
}
