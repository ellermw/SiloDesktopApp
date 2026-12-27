using System.Collections.Concurrent;
using System.Net;
using System.Reflection;
using System.Text.Json;
using Microsoft.UI.Xaml.Controls;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Playback;
using SiloPlayer.Core.Services;
using SiloPlayer.Player;
using SiloPlayer.Services;

internal static class SubtitleCueAuthorityNativeFixture
{
    internal static async Task RunAsync(StackPanel parent)
    {
        var mode = Environment.GetEnvironmentVariable("SILO_NATIVE_SUBTITLE_IDENTITY_CASE") ?? "";
        var modes = new[] { "integrated", "worker", "redirect", "declared", "stream", "worker-redirect", "worker-redirect-declared", "worker-redirect-stream", "switch-during-reload", "failed-reload-reselect",
            "sync-progress-late-success", "sync-progress-late-failure", "sync-progress-restart", "sync-progress-budget", "sync-progress-startup",
            "sync-progress-inventory-order", "sync-progress-notices" };
        if (mode.Length > 0 && !modes.Contains(mode)) throw new InvalidOperationException("Unknown cue authority scope.");
        foreach (var scenario in mode.Length == 0 ? modes : [mode]) await CheckAsync(scenario);
    }

    private static async Task CheckAsync(string scenario)
    {
        var assets = Path.GetFullPath(Path.Combine(Environment.GetEnvironmentVariable("SILO_NATIVE_TEST_READER_FIXTURES")!, "..", "fixtures", "subtitle-identity"));
        var bytes = await File.ReadAllBytesAsync(Path.Combine(assets, "english.srt"));
        var reselect = scenario is "switch-during-reload" or "failed-reload-reselect";
        if (reselect) bytes = System.Text.Encoding.UTF8.GetBytes("1\n00:00:02,000 --> 00:00:04,000\nCorrected timing\n\n");
        var declared = scenario.EndsWith("declared", StringComparison.Ordinal);
        var streamed = scenario.EndsWith("stream", StringComparison.Ordinal);
        var workerRedirect = scenario.StartsWith("worker-redirect", StringComparison.Ordinal);
        using var integrated = new CueServer(bytes) { Mode = declared ? "declared" : streamed ? "stream" : "normal" };
        using var worker = new CueServer(bytes);
        if (scenario == "redirect") { integrated.Mode = "redirect"; integrated.Redirect = worker.Origin + "/captions.srt"; worker.Mode = "normal"; }
        if (workerRedirect) { worker.Mode = "redirect"; worker.Redirect = integrated.Origin + "/captions.srt"; }
        var wire = new Wire();
        using var http = new HttpClient(wire);
        var api = new SiloApiClient(http); api.SetBaseUrl(integrated.Origin);
        // Generated proofs belong only to this isolated fixture; only header
        // presence is observed or recorded, never their random values.
        api.BeginAuthenticationSession(Guid.NewGuid().ToString("N"));
        api.SetProfile("synthetic-cue", Guid.NewGuid().ToString("N"));
        using var auth = new AuthService(api, new AuthApi(api));
        var playback = new PlaybackApi(api); var catalog = new CatalogApi(api);
        using var service = new PlayerService(playback, catalog, auth, api,
            new SettingsService(Path.Combine(Program.ResultDirectory, "cue-" + scenario)), new SettingsApi(api));
        using var manager = new PlaybackManager(playback, catalog, auth, api);
        var key = "external-" + new string('a', 64);
        var track = new SubtitleTrackInfo { Index = 0, Source = "external", Codec = "srt", Language = "en", SyncKey = key,
            Url = scenario == "worker" || workerRedirect ? worker.Origin + "/captions.srt" : integrated.Origin + "/api/v2/stream/fixture/subtitles/0" };
        var session = new PlaybackStartResponse { SessionId = "cue-session", ProtocolVersion = 3, MediaFileId = 42, PlayMethod = "direct", SubtitleUrls = [track] };
        typeof(PlaybackManager).GetProperty("CurrentSession")!.SetValue(manager, session);
        Set(manager, "_sessionId", session.SessionId);
        manager.UseWatchDetail(new() { ContentId = "movie", SeriesId = "series", Versions = [new() { FileId = 42 }] });
        using var mpv = new MpvPlayer(); mpv.Initialize(16, 16); mpv.SetProperty("ao", "null"); mpv.SetProperty("video", "no");
        Set(service, "_mpv", mpv); Set(service, "_playbackManager", manager);
        typeof(PlayerService).GetProperty("State")!.SetValue(service, PlayerState.Expanded);
        typeof(PlayerService).GetProperty("ContentId")!.SetValue(service, "movie");
        var loaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        mpv.FileLoaded += () => loaded.TrySetResult(); mpv.LoadFile(Path.Combine(assets, "tracks.mkv"));
        await loaded.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var paused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnPaused(bool value) { if (value) paused.TrySetResult(); }
        mpv.PauseChanged += OnPaused;
        try { mpv.Pause(); if (!mpv.IsPaused) await paused.Task.WaitAsync(TimeSpan.FromSeconds(4)); }
        finally { mpv.PauseChanged -= OnPaused; }
        Require(mpv.AddSubtitle(Path.Combine(assets, "english.srt"), "Previous cue", "en", select: true), "Cue fixture could not establish its applied subtitle.");
        var previousSid = (int)Math.Round(mpv.GetPropertyDouble("sid"));
        ((Dictionary<int, int>)Get(service, "_loadedExternalSubtitleSids")!)[0] = previousSid;
        Set(service, "_activeSubtitleServerIndex", 0);
        using var lifetime = new CancellationTokenSource();
        Set(service, "_subtitleSyncCts", lifetime);
        Set(service, "_subtitleSyncOwner", Get(service, "_activeAuthority"));
        Set(service, "_subtitleSyncAuthority", api.CaptureContext());
        Set(service, "_subtitleSyncSession", session.SessionId);
        Set(service, "_subtitleSyncFile", 42);
        var entryType = typeof(PlayerService).GetNestedType("SyncEntry", BindingFlags.NonPublic)!;
        var entry = Activator.CreateInstance(entryType, nonPublic: true)!;
        entryType.GetField("State")!.SetValue(entry, new SubtitleSyncState { Key = key, MediaFileId = 42, Source = "external",
            Format = "srt", Language = "en", Timing = new() { OffsetMs = 75 } });
        var entries = Get(service, "_subtitleSyncEntries")!;
        entries.GetType().GetMethod("Add")!.Invoke(entries, [key, entry]);
        Task? reload = null;
        try
        {
            if (scenario.StartsWith("sync-progress-", StringComparison.Ordinal))
            {
                if (scenario is "sync-progress-late-success" or "sync-progress-late-failure")
                    await CheckSyncProgressAsync(service, wire, integrated, entry, lifetime.Token, scenario == "sync-progress-late-failure");
                else if (scenario == "sync-progress-notices")
                    await CheckSyncNoticesAsync(service, manager, wire, integrated, worker, entry, lifetime.Token);
                else await CheckPollingAsync(service, wire, entry, lifetime.Token, scenario);
                return;
            }
            if (reselect)
            {
                await CheckStaleReselectionAsync(service, manager, mpv, integrated, track, entry, lifetime.Token,
                    assets, bytes, previousSid, scenario == "failed-reload-reselect");
                return;
            }
            reload = (Task)Call(service, "ReloadCorrectedSubtitleAsync", entry, lifetime.Token, false)!;
            if (declared || streamed)
            {
                await integrated.GateReached.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Require(integrated.AttemptedBytes >= (declared ? 1 : SubtitleSidecarFile.MaxBytes + 1), "The body-limit probe did not reach its structural HTTP boundary.");
                try { await reload.WaitAsync(TimeSpan.FromSeconds(1)); }
                catch (TimeoutException ex) { throw new InvalidOperationException("Corrected cue read waited for an oversized held body instead of enforcing its declared/stream limit.", ex); }
            }
            else await reload.WaitAsync(TimeSpan.FromSeconds(5));
            var succeeds = scenario is "integrated" or "worker" or "worker-redirect";
            var mappedSid = ((Dictionary<int, int>)Get(service, "_loadedExternalSubtitleSids")!)[0];
            var error = entryType.GetField("Error")!.GetValue(entry) as string;
            Program.Log($"Cue boundary {scenario}: integratedRequests={integrated.Headers.Count}, workerRequests={worker.Headers.Count}, workerProofPresent={worker.Headers.Any(h => h.Proof)}, errorPresent={error != null}.");
            if (scenario == "redirect") Require(worker.Headers.IsEmpty,
                "A corrected integrated cue redirect forwarded a request or profile proof to another origin.");
            Require(mpv.IsPaused && service.ActiveSubtitleServerIndex == 0, "Cue reload changed playback pause or its selected server index.");
            if (succeeds)
                Require(mappedSid > 0 && mappedSid != previousSid && mpv.GetPropertyDouble("sid") == mappedSid && error == null,
                    "An authorized cue reload did not apply its new native SID.");
            else
                Require(mappedSid == previousSid && mpv.GetPropertyDouble("sid") == previousSid && error != null &&
                    ((List<string>)Get(service, "_subtitleSyncFiles")!).Count == 0,
                    "A refused redirect/oversized cue replaced the applied subtitle or left an attached file.");
            if (scenario == "worker" || workerRedirect) Require(worker.Headers.TryPeek(out var workerHeaders) && !workerHeaders.Authorization && !workerHeaders.Profile && !workerHeaders.Proof,
                "A corrected worker cue request received account/profile credentials.");
            if (workerRedirect) Require(worker.Headers.Count == 1 && integrated.Headers.Count == 1 &&
                integrated.Headers.All(headers => !headers.Authorization && !headers.Profile && !headers.Proof),
                "A worker redirect failed to reach its target or introduced account/profile credentials at the next origin.");
            if (scenario == "integrated") Require(integrated.Headers.TryPeek(out var integratedHeaders) && integratedHeaders.Authorization && integratedHeaders.Profile && integratedHeaders.Proof,
                "An integrated cue request lost its captured account/profile authority.");
            Program.Log($"PASS: actual corrected cue {scenario} authority/body boundary retains native selection and pause.");
        }
        finally
        {
            lifetime.Cancel(); integrated.Release.TrySetResult(); worker.Release.TrySetResult();
            if (reload != null) try { await reload.WaitAsync(TimeSpan.FromSeconds(5)); } catch (OperationCanceledException) { }
            Call(service, "StopSubtitleSync"); Set(service, "_mpv", null); Set(service, "_playbackManager", null);
        }
    }

    private static HttpResponseMessage JsonResponse(object body)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(
            JsonSerializer.Serialize(body), System.Text.Encoding.UTF8, "application/json") };
        response.Headers.ETag = new("\"sync-revision\"");
        return response;
    }
    private static HttpResponseMessage Snapshot(object subtitle) => JsonResponse(new { subtitle });

    private static async Task WaitForReadAsync(object gate, object target)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (true)
        {
            lock (gate) if (!(bool)target.GetType().GetField("Reading")!.GetValue(target)!) return;
            await Task.Delay(10, timeout.Token);
        }
    }

    private static async Task CheckSyncProgressAsync(PlayerService service, Wire wire, CueServer server, object entry,
        CancellationToken ct, bool fail)
    {
        var gate = Get(service, "_subtitleSyncGate")!;
        var entries = (System.Collections.IDictionary)Get(service, "_subtitleSyncEntries")!;
        var type = entry.GetType();
        var key = ((SubtitleSyncState)type.GetField("State")!.GetValue(entry)!).Key;
        type.GetField("WatchedJobId")!.SetValue(entry, "5");
        var timing = new { offset_ms = 75, scale = 1 };
        void Push(string status) => Call(service, "ApplySubtitleSyncEvent", JsonSerializer.SerializeToElement(new
        {
            session_id = "cue-session", file_id = 42, sync_key = key, timing,
            job = new { id = "5", status, result = timing }
        }), false);
        var watchedRead = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var held = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var reads = 0;
        wire.Reply = request =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/stored-10", StringComparison.Ordinal)) return watchedRead.Task;
            if (request.RequestUri.AbsolutePath.EndsWith("/stored-11", StringComparison.Ordinal))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden));
            if (request.RequestUri.AbsolutePath.EndsWith("/stored-9", StringComparison.Ordinal))
                return Task.FromResult(Snapshot(new { key = "stored-9", media_file_id = 42, sync = new { id = "6", status = "synced" } }));
            if (Interlocked.Increment(ref reads) != 1) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden));
            started.SetResult();
            return held.Task;
        };
        server.Mode = "held";
        Push("running");
        var start = (DateTimeOffset)type.GetField("Started")!.GetValue(entry)!;
        void Tick(int seconds) => Call(service, "PollSubtitleSync", start.AddSeconds(seconds), ct);
        Push("running");
        Require(reads == 0, "Progress bypassed the polling tick.");
        Tick(3);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Require(reads == 1, "The pending confirmation did not start on the tick.");
        lock (gate) Call(service, "ApplySubtitleSyncState", new SubtitleSyncState { Key = "stored-9", MediaFileId = 42,
            Sync = new() { Id = "6", Status = "running" } }, ct, false);
        object Watch(string id)
        {
            var watchedKey = "stored-" + id;
            lock (gate)
            {
                Call(service, "ApplySubtitleSyncState", new SubtitleSyncState { Key = watchedKey, MediaFileId = 42,
                    Sync = new() { Id = id, Status = "running" } }, ct, false);
                type.GetField("WatchedJobId")!.SetValue(entries[watchedKey], id);
                return entries[watchedKey]!;
            }
        }
        var delayed = Watch("10");
        var failed = Watch("11");
        for (var i = 0; i < 20; i++) Push("running");
        Tick(6);
        var other = entries["stored-9"]!;
        await WaitForReadAsync(gate, other);
        await WaitForReadAsync(gate, failed);
        Require((bool)type.GetField("Reading")!.GetValue(delayed)! && type.GetField("Error")!.GetValue(failed) != null,
            "The other watched jobs did not reach the held and failed reads.");
        Require(((SubtitleSyncState)type.GetField("State")!.GetValue(other)!).Sync?.Status == "synced" && reads == 1,
            "A busy key blocked fallback polling or started overlapping confirmations.");

        Push("synced");
        await server.GateReached.Task.WaitAsync(TimeSpan.FromSeconds(5));
        held.SetResult(fail ? new HttpResponseMessage(HttpStatusCode.Forbidden) :
            Snapshot(new { key, media_file_id = 42, timing, sync = new { id = "5", status = "running" } }));
        await WaitForReadAsync(gate, entry);
        Tick(9);
        Require(reads == 1 && type.GetField("Error")!.GetValue(entry) == null &&
            Equals(Get(service, "_subtitleSyncApplyingKey"), key) && Equals(Get(service, "_subtitleSyncApplyingJob"), "5"),
            "A superseded confirmation retried or replaced the applying notice.");
        watchedRead.SetResult(fail ? new HttpResponseMessage(HttpStatusCode.NotFound) :
            Snapshot(new { key = "stored-10", media_file_id = 42, sync = new { id = "10", status = "running", progress = .5 } }));
        await WaitForReadAsync(gate, delayed);
        Require(fail ? !entries.Contains("stored-10") : ((SubtitleSyncState)type.GetField("State")!.GetValue(delayed)!).Sync?.Progress == .5,
            "The unrelated watched response was not applied to its own entry.");
        var second = Watch("12");
        lock (gate)
        {
            Call(service, "ApplySubtitleSyncState", new SubtitleSyncState { Key = "stored-12", MediaFileId = 42,
                Sync = new() { Id = "12", Status = "failed" } }, ct, true);
            Require(type.GetField("AnnouncedJobId")!.GetValue(second) == null,
                "A watched failure was consumed while another track was applying.");
        }
        Tick(310);
        Require((bool)type.GetProperty("TimedOut")!.GetValue(failed)! && Equals(Get(service, "_subtitleSyncApplyingKey"), key) &&
            Equals(Get(service, "_subtitleSyncApplyingJob"), "5"), "Another job's progress, removal or deadline replaced the applying notice.");
        server.Release.TrySetResult();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (true)
        {
            lock (gate) if (type.GetField("LastAppliedTiming")!.GetValue(entry) != null) break;
            await Task.Delay(10, timeout.Token);
        }
        Require(Get(service, "_subtitleSyncApplyingKey") == null, "Loading corrected cues did not finish the owned notice.");
        lock (gate)
        {
            var older = Watch("13");
            Tick(315);
            Require((bool)type.GetProperty("TimedOut")!.GetValue(older)! && Equals(Get(service, "_subtitleSyncNoticeOwner"), (key, "5")),
                "An unrelated deadline replaced the success notice before it expired.");
            if (fail)
            {
                Call(service, "ApplySubtitleSyncState", new SubtitleSyncState { Key = "stored-12", MediaFileId = 42,
                    Sync = new() { Id = "14", Status = "failed" } }, ct, false);
                Call(service, "ClearSubtitleSyncNotice", type.GetField("State")!.GetValue(entry));
                Require(type.GetField("AnnouncedJobId")!.GetValue(second) == null &&
                    Equals(Get(service, "_subtitleSyncNoticeOwner"), ("stored-11", "11")),
                    "A superseded failure displaced the deferred timeout when the notice was cleared.");
            }
        }
        using var noticeTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(9));
        while (!fail)
        {
            lock (gate) if (Equals(type.GetField("AnnouncedJobId")!.GetValue(second), "12"))
            {
                Require(Equals(Get(service, "_subtitleSyncNoticeOwner"), ("stored-12", "12")),
                    "The deferred failure did not own the overlay after success expired.");
                break;
            }
            await Task.Delay(20, noticeTimeout.Token);
        }
        Program.Log($"PASS: queued progress retires on terminal push (late failure={fail}) while other watched keys poll independently.");
    }

    private static async Task CheckSyncNoticesAsync(PlayerService service, PlaybackManager manager, Wire wire,
        CueServer first, CueServer second, object entry, CancellationToken ct)
    {
        var gate = Get(service, "_subtitleSyncGate")!;
        var entries = (System.Collections.IDictionary)Get(service, "_subtitleSyncEntries")!;
        object? Field(object row, string name) => entry.GetType().GetField(name)!.GetValue(row);
        var key = ((SubtitleSyncState)Field(entry, "State")!).Key;
        var timing = new SubtitleTiming { OffsetMs = 75 };
        object Update(string id, string status, bool reset = false)
        {
            var track = id == "5" ? key : "stored-" + id;
            lock (gate)
            {
                Call(service, "ApplySubtitleSyncState", new SubtitleSyncState { Key = track, MediaFileId = 42,
                    Timing = status == "synced" && !reset ? timing : new(),
                    Sync = new() { Id = id, Status = status, Result = status == "synced" ? timing : null } }, ct, false);
                var row = entries[track]!;
                entry.GetType().GetField("WatchedJobId")!.SetValue(row, id);
                return row;
            }
        }
        async Task WaitForAsync(object row, string name)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while (true)
            {
                lock (gate) if (Field(row, name) != null) return;
                await Task.Delay(10, timeout.Token);
            }
        }
        void Dismiss(object row) => Call(service, "ClearSubtitleSyncNotice", Field(row, "State"));
        bool Owns(string track, string id) => Equals(Get(service, "_subtitleSyncNoticeOwner"), (track, id));

        manager.CurrentSession!.SubtitleUrls.Add(new SubtitleTrackInfo { Index = 1, Source = "downloaded", Codec = "srt",
            SyncKey = "stored-6", Url = second.Origin + "/captions.srt" });
        first.Mode = second.Mode = "held";
        Update("5", "running");
        var next = Update("6", "running");
        var failed = Update("8", "running");
        Update("8", "failed");
        Require(Owns("stored-8", "8"), "The watched failure did not arrive first.");
        Update("5", "synced");
        await first.GateReached.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Require(Owns(key, "5") && Equals(Field(failed, "PendingOutcomeJobId"), "8"), "Applying consumed an interrupted result.");
        Set(service, "_activeSubtitleServerIndex", 1);
        Update("6", "synced");
        await second.GateReached.Task.WaitAsync(TimeSpan.FromSeconds(5));
        first.Mode = "reject";
        first.Release.TrySetResult();
        await WaitForAsync(entry, "Error");
        Require(Owns("stored-6", "6") && Field(entry, "AnnouncedJobId") == null, "A late cue failure displaced the active application.");
        second.Release.TrySetResult();
        await WaitForAsync(next, "LastAppliedTiming");

        var reset = Update("9", "running");
        Update("9", "synced");
        Require(Equals(Field(reset, "PendingOutcomeJobId"), "9"), "The inactive correction was not deferred.");
        Update("9", "synced", reset: true);
        var recovered = Update("10", "running");
        var suspended = Update("11", "running");
        wire.Reply = _ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden));
        Call(service, "PollSubtitleSync", DateTimeOffset.UtcNow, ct);
        await WaitForReadAsync(gate, recovered);
        await WaitForReadAsync(gate, suspended);
        Update("10", "running");
        lock (gate)
        {
            Require(Owns("stored-6", "6") && Field(suspended, "Error") != null, "A read warning displaced the protected success.");
            Dismiss(next);
            Require(Owns(key, "5") && Field(entry, "CueLoad")?.ToString() == "Failed", "Deferred cue failure became a sync success.");
            Dismiss(entry);
            Require(Owns("stored-8", "8"), "The interrupted terminal failure was not replayed.");
            Dismiss(failed);
            Require(Owns("stored-11", "11") && Field(reset, "AnnouncedJobId") == null,
                "A reset success or recovered read hid the outstanding read failure.");
            Dismiss(suspended);
            Require(Equals(Get(service, "_subtitleSyncNoticeOwner"), (default(string), default(string))), "An obsolete notice survived the queue.");
        }
        Program.Log("PASS: interrupted results and cue/read failures survive overlay changes; resets and recovery cancel stale feedback.");
    }

    private static async Task CheckPollingAsync(PlayerService service, Wire wire, object entry, CancellationToken ct, string scenario)
    {
        var gate = Get(service, "_subtitleSyncGate")!;
        var entries = (System.Collections.IDictionary)Get(service, "_subtitleSyncEntries")!;
        var type = entry.GetType();
        SubtitleSyncState State(object target) => (SubtitleSyncState)type.GetField("State")!.GetValue(target)!;
        var key = State(entry).Key;
        var jobId = "5";
        object Row(string track, string status = "running", double progress = .1) =>
            new { key = track, media_file_id = 42, sync = new { id = jobId, status, progress } };
        void Tick(int seconds) => Call(service, "PollSubtitleSync", DateTimeOffset.UtcNow.AddSeconds(seconds), ct);
        var inventory = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        Func<string, Task<HttpResponseMessage>> read = _ => throw new InvalidOperationException("Unexpected status read.");
        wire.Reply = request => request.RequestUri!.Segments.Last() switch
        {
            "status" => Task.FromResult(JsonResponse(new { state = "available" })),
            "sync" => inventory.Task,
            var track => read(track)
        };
        if (scenario == "sync-progress-startup")
        {
            entries.Clear();
            var confirmed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var reads = 0;
            read = track =>
            {
                if (++reads == 2) confirmed.TrySetResult();
                if (reads == 3) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
                return Task.FromResult(Snapshot(Row(track, progress: reads == 1 ? .1 : .6)));
            };
            _ = (Task)Call(service, "RunSubtitleSyncAsync", ct)!;
            void Push() => Call(service, "ApplySubtitleSyncEvent", JsonSerializer.SerializeToElement(new
            {
                session_id = "cue-session", file_id = 42, sync_key = key, timing = new { offset_ms = 0, scale = 1 },
                job = new { id = jobId, status = "running", progress = .6 }
            }), false);
            Push();
            var discovered = entries[key]!;
            await WaitForReadAsync(gate, discovered);
            Require(State(discovered).Sync?.Progress == .1, "The per-key read did not establish a job during startup.");
            Push();
            await confirmed.Task.WaitAsync(TimeSpan.FromSeconds(8));
            await WaitForReadAsync(gate, discovered);
            Require(State(discovered).Sync?.Progress == .6, "Startup inventory blocked confirmation.");
            Push();
            Tick(3);
            await WaitForReadAsync(gate, discovered);
            Require(!entries.Contains(key), "A newer automatic 404 did not remove the discovered job.");
            inventory.SetResult(JsonResponse(new { subtitles = new[] { Row(key), Row("stored-99", "synced") } }));
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while (true)
            {
                lock (gate) if (entries.Contains("stored-99")) break;
                await Task.Delay(10, timeout.Token);
            }
            Require(!entries.Contains(key), "The delayed startup inventory resurrected a removed job.");
            inventory = new(TaskCreationOptions.RunContinuationsAsynchronously);
            inventory.SetResult(JsonResponse(new { subtitles = new[] { Row(key) } }));
            await (Task)Call(service, "ReloadSubtitleSyncInventoryAsync", ct)!;
            Require(State(entries[key]!).Sync?.Progress == .1, "A newer inventory could not rediscover the removed key.");
        }
        else if (scenario == "sync-progress-inventory-order")
        {
            entries.Clear();
            var capability = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
            wire.Reply = request => request.RequestUri!.Segments.Last() == "status" ? capability.Task :
                Task.FromResult(JsonResponse(new { subtitles = new[] { Row(key) } }));
            var older = (Task)Call(service, "ReloadSubtitleSyncInventoryAsync", ct)!;
            wire.Reply = request => Task.FromResult(request.RequestUri!.Segments.Last() == "status"
                ? JsonResponse(new { state = "available" }) : JsonResponse(new { subtitles = new[] { Row("stored-99") } }));
            await (Task)Call(service, "ReloadSubtitleSyncInventoryAsync", ct)!;
            Require(entries.Contains("stored-99") && !entries.Contains(key), "Newer inventory did not finish first.");
            capability.SetResult(JsonResponse(new { state = "available" }));
            await older;
            Require(entries.Contains("stored-99") && !entries.Contains(key), "Older inventory restored a previously unknown, omitted key.");
        }
        else if (scenario == "sync-progress-budget")
        {
            entries.Clear();
            var keys = Enumerable.Range(1, 40).Select(i => $"stored-{i}").Append(key).ToArray();
            inventory.SetResult(JsonResponse(new { subtitles = keys.Select(k => Row(k)) }));
            await (Task)Call(service, "ReloadSubtitleSyncInventoryAsync", ct)!;
            var nearExpiry = ((DateTimeOffset)type.GetField("Started")!.GetValue(entries[keys[0]])!).AddSeconds(297);
            type.GetField("WatchedJobId")!.SetValue(entries["stored-40"], jobId);
            var held = new Dictionary<string, TaskCompletionSource<HttpResponseMessage>>();
            read = track =>
            {
                var response = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
                held.Add(track, response);
                return response.Task;
            };
            Tick(3); Tick(6);
            Require(held.Count == 4 && held.ContainsKey(key) && held.ContainsKey("stored-40"),
                "The polling budget was exceeded or the active and watched tracks were starved.");
            var first = held.Keys.ToHashSet();
            foreach (var (track, response) in held) response.SetResult(Snapshot(Row(track)));
            foreach (var track in first) await WaitForReadAsync(gate, entries[track]!);
            held.Clear();
            Tick(9);
            Require(held.Count == 4 && held.Keys.Except(first).Any(), "The queue did not rotate to unserved tracks.");
            foreach (var (track, response) in held) response.SetResult(Snapshot(Row(track)));
            foreach (var track in held.Keys) await WaitForReadAsync(gate, entries[track]!);
            held.Clear();
            var fresh = entries["stored-39"]!;
            type.GetField("WatchedJobId")!.SetValue(fresh, jobId);
            type.GetField("LastPush")!.SetValue(fresh, DateTimeOffset.UtcNow);
            Tick(0);
            Require(held.Count == 3 && held.ContainsKey("stored-40") && !held.ContainsKey("stored-39"),
                "An eligible watched read consumed the other watched job's reservation.");
            lock (gate) Call(service, "ApplySubtitleSyncState", State(fresh), ct, true);
            Call(service, "PollSubtitleSync", nearExpiry, ct);
            Require(held.Count == 4 && held.ContainsKey("stored-39"), "A late watched confirmation was blocked by held reads.");
            foreach (var (track, response) in held) response.SetResult(Snapshot(Row(track)));
            foreach (var track in held.Keys) await WaitForReadAsync(gate, entries[track]!);
            held.Clear();
            type.GetField("WatchedJobId")!.SetValue(fresh, null);
            type.GetField("LastPush")!.SetValue(entries[key], DateTimeOffset.UtcNow);
            Tick(0);
            Require(held.Count == 3 && !held.ContainsKey(key), "Background reads filled the active confirmation slot.");
            lock (gate) Call(service, "ApplySubtitleSyncState", new SubtitleSyncState { Key = key, MediaFileId = 42,
                Sync = new() { Id = jobId, Status = "running" } }, ct, true);
            Tick(1);
            Require(held.Count == 4 && held.ContainsKey(key), "Held background reads blocked the newly eligible confirmation.");
            held[key].SetResult(new HttpResponseMessage(HttpStatusCode.Forbidden));
            await WaitForReadAsync(gate, entries[key]!);
            held.Remove(key);
            var waiting = keys.First(k => k != key && !held.ContainsKey(k));
            type.GetField("WatchedJobId")!.SetValue(entries[waiting], jobId);
            lock (gate) Call(service, "ApplySubtitleSyncState", State(entries[waiting]!), ct, true);
            Call(service, "PollSubtitleSync", nearExpiry, ct);
            Require(type.GetField("Error")!.GetValue(entries[key]) != null && held.Count == 4 && held.ContainsKey(waiting),
                "A suspended active job reserved the last slot ahead of a watched confirmation near expiry.");
            Tick(310);
            Require(keys.All(k => (bool)type.GetProperty("TimedOut")!.GetValue(entries[k])!),
                "Full polling slots prevented deadline checks.");
        }
        else
        {
            foreach (var reply in new[] { "running", "missing", "failure", "inventory-first" })
            {
                jobId = (int.Parse(jobId) + 1).ToString();
                lock (gate) Call(service, "ApplySubtitleSyncState", new SubtitleSyncState { Key = key, MediaFileId = 42,
                    Sync = new() { Id = jobId, Status = "running" } }, ct, false);
                var held = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
                read = _ => held.Task;
                Tick(297); Tick(300);
                Require((bool)type.GetProperty("TimedOut")!.GetValue(entry)! && (bool)type.GetField("Reading")!.GetValue(entry)!,
                    "The held read did not cross its deadline.");
                inventory = new(TaskCreationOptions.RunContinuationsAsynchronously);
                var refresh = (Task)Call(service, "SubtitleSyncActionAsync", "", "refresh")!;
                void CompleteInventory() => inventory.SetResult(JsonResponse(new { subtitles = new[] { Row(key, "synced") } }));
                if (reply == "inventory-first") { CompleteInventory(); await refresh; }
                held.SetResult(reply switch
                {
                    "missing" => new HttpResponseMessage(HttpStatusCode.NotFound),
                    "failure" => new HttpResponseMessage(HttpStatusCode.Forbidden),
                    _ => Snapshot(Row(key))
                });
                await WaitForReadAsync(gate, entry);
                Require(ReferenceEquals(entries[key], entry) && type.GetField("Error")!.GetValue(entry) == null,
                    "An expired request removed or stopped the restarted job.");
                if (reply != "inventory-first") { CompleteInventory(); await refresh; }
                Require(State(entry).Sync?.Status == "synced", "An expired poll superseded the reload inventory.");
            }
        }
        Program.Log($"PASS: {scenario} polling boundaries.");
    }

    private static async Task CheckStaleReselectionAsync(PlayerService service, PlaybackManager manager, MpvPlayer mpv,
        CueServer server, SubtitleTrackInfo track, object entry, CancellationToken ct, string assets, byte[] corrected, int previousSid, bool fail)
    {
        var sids = (Dictionary<int, int>)Get(service, "_loadedExternalSubtitleSids")!;
        var files = (Dictionary<int, string>)Get(service, "_prefetchedSubtitleFiles")!;
        var other = new SubtitleTrackInfo { Index = 1, Source = "external", Codec = "srt", Language = "ja",
            Url = server.Origin + "/other.srt" };
        manager.CurrentSession!.SubtitleUrls.Add(other);
        Require(mpv.AddSubtitle(Path.Combine(assets, "japanese.srt"), "Other cue", "ja"), "Could not cache the other track.");
        var otherSid = mpv.GetSubtitleTrackIds(externalOnly: true).Max();
        sids[other.Index] = otherSid;
        mpv.SetSubtitleTrack(previousSid);
        // These are the timing-change path's invalidation and corrected read.
        // The old active SID must remain visible, but no longer be reusable.
        Call(service, "InvalidateSubtitleTimingCache", track.SyncKey);
        Require(mpv.GetPropertyDouble("sid") == previousSid, "Timing invalidation removed the applied captions before replacement.");
        server.Mode = fail ? "reject" : "held";
        var reload = (Task)Call(service, "ReloadCorrectedSubtitleAsync", entry, ct, false)!;
        try
        {
            if (fail)
            {
                await reload.WaitAsync(TimeSpan.FromSeconds(5));
                Require(entry.GetType().GetField("Error")!.GetValue(entry) != null && mpv.GetPropertyDouble("sid") == previousSid,
                    "A failed corrected read did not retain the applied captions and expose its error.");
            }
            else
            {
                await server.GateReached.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Require(!reload.IsCompleted, "The corrected read was not held before the newer choice.");
            }
            // SelectSubtitleSidecar takes its caller's current-selection check (#75); these direct selections are current.
            Require((bool)Call(service, "SelectSubtitleSidecar", other, (Func<bool>)(() => true))!, "Could not switch to the cached other track.");
            Set(service, "_activeSubtitleServerIndex", other.Index);
            server.Release.TrySetResult();
            await reload.WaitAsync(TimeSpan.FromSeconds(5));
            Require(mpv.GetPropertyDouble("sid") == otherSid && !files.ContainsKey(track.Index),
                "An old corrected read replaced the newer choice or registered discarded bytes.");
            // A direct cached selection must refuse the stale SID too, even
            // before the asynchronous selection preflight downloads new cues.
            Require(!(bool)Call(service, "SelectSubtitleSidecar", track, (Func<bool>)(() => true))! && mpv.GetPropertyDouble("sid") == otherSid,
                "Selecting the old track silently reused its stale-timing SID.");
            server.Mode = "normal";
            var reads = server.Headers.Count;
            await ((Task)Call(service, "PrefetchSubtitleSidecarForOwnerAsync", track, null)!).WaitAsync(TimeSpan.FromSeconds(5));
            Require(server.Headers.Count == reads + 1 && files.TryGetValue(track.Index, out var path) &&
                File.ReadAllBytes(path).SequenceEqual(corrected) && mpv.GetPropertyDouble("sid") == otherSid,
                "Reselecting a timing-invalidated track did not fetch fresh corrected cues before switching.");
            Require((bool)Call(service, "SelectSubtitleSidecar", track, (Func<bool>)(() => true))!, "Fresh corrected cues could not be selected.");
            Set(service, "_activeSubtitleServerIndex", track.Index);
            var newSid = sids[track.Index];
            Require(newSid != previousSid && mpv.GetPropertyDouble("sid") == newSid && mpv.IsPaused &&
                !mpv.GetSubtitleTrackIds(externalOnly: true).Contains(previousSid),
                "Fresh selection reused the stale SID, retained it in mpv, or changed pause.");
            await ((Task)Call(service, "PrefetchSubtitleSidecarForOwnerAsync", track, null)!).WaitAsync(TimeSpan.FromSeconds(5));
            Require((bool)Call(service, "SelectSubtitleSidecar", track, (Func<bool>)(() => true))! && sids[track.Index] == newSid && server.Headers.Count == reads + 1,
                "The successful replacement remained stale instead of being reusable.");
            Program.Log($"PASS: {(fail ? "failed" : "switched-away")} corrected read retains applied captions and reselects only fresh cues.");
        }
        finally
        {
            server.Release.TrySetResult();
            await reload.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    private static void Require(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
    private static object? Call(object target, string name, params object?[] args) => target.GetType().GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(target, args);
    private static object? Get(object target, string name) => target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(target);
    private static void Set(object target, string name, object? value) => target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(target, value);
    private sealed class Wire : HttpMessageHandler
    {
        public Func<HttpRequestMessage, Task<HttpResponseMessage>>? Reply;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Reply?.Invoke(request).WaitAsync(cancellationToken) ?? Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") });
    }
    private sealed record HeaderPresence(bool Authorization, bool Profile, bool Proof);
    private sealed class CueServer : IDisposable
    {
        private readonly HttpListener listener = new();
        public string Origin { get; }
        public string Mode = "normal";
        public string? Redirect;
        public long AttemptedBytes;
        public ConcurrentQueue<HeaderPresence> Headers { get; } = new();
        public TaskCompletionSource GateReached { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public CueServer(byte[] subtitle)
        {
            var reserve = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0); reserve.Start();
            var port = ((IPEndPoint)reserve.LocalEndpoint).Port; reserve.Stop();
            Origin = $"http://127.0.0.1:{port}"; listener.Prefixes.Add(Origin + "/"); listener.Start();
            _ = Task.Run(async () =>
            {
                while (listener.IsListening)
                {
                    HttpListenerContext context;
                    try { context = await listener.GetContextAsync(); } catch (Exception) when (!listener.IsListening) { break; }
                    Headers.Enqueue(new(context.Request.Headers["Authorization"] != null, context.Request.Headers["X-Profile-Id"] != null, context.Request.Headers["X-Profile-Token"] != null));
                    try
                    {
                        var response = context.Response;
                        if (Mode == "held") { GateReached.TrySetResult(); await Release.Task; }
                        if (Mode == "reject") { response.StatusCode = 503; response.Close(); continue; }
                        if (Mode == "redirect") { response.StatusCode = 302; response.RedirectLocation = Redirect; response.Close(); continue; }
                        response.ContentType = "application/x-subrip";
                        if (Mode == "declared")
                        {
                            response.ContentLength64 = SubtitleSidecarFile.MaxBytes + 1;
                            Interlocked.Increment(ref AttemptedBytes);
                            await response.OutputStream.WriteAsync(subtitle.AsMemory(0, 1));
                            await response.OutputStream.FlushAsync(); GateReached.TrySetResult();
                            await Release.Task;
                        }
                        else if (Mode == "stream")
                        {
                            response.SendChunked = true;
                            var body = new byte[SubtitleSidecarFile.MaxBytes + 1];
                            subtitle.CopyTo(body, 0); Array.Fill(body, (byte)'\n', subtitle.Length, body.Length - subtitle.Length);
                            for (var offset = 0; offset < body.Length; offset += 65536)
                            {
                                var count = Math.Min(65536, body.Length - offset); Interlocked.Add(ref AttemptedBytes, count);
                                await response.OutputStream.WriteAsync(body.AsMemory(offset, count));
                            }
                            await response.OutputStream.FlushAsync(); GateReached.TrySetResult();
                            await Release.Task;
                        }
                        else { response.ContentLength64 = subtitle.Length; await response.OutputStream.WriteAsync(subtitle); }
                        response.Close();
                    }
                    catch (Exception ex) when (ex is HttpListenerException or IOException or ObjectDisposedException)
                    { GateReached.TrySetResult(); }
                }
            });
        }
        public void Dispose() { Release.TrySetResult(); listener.Close(); }
    }
}
