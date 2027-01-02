using System.Buffers.Binary;
using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.UI.Xaml;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Playback;
using SiloPlayer.Core.Services;
using SiloPlayer.Player;
using SiloPlayer.Services;

internal static partial class ActualTransportReloadNativeFixture
{
    internal static async Task PlannedCopiesAsync(Window owner)
    {
        foreach (var scenario in new[] { "copy-resumed", "copy-short", "copy-entire", "copy-growing", "copy-refused", "copy-timeout", "copy-audiobook",
            "copy-load-handoff", "copy-refused-handoff", "copy-dependency", "copy-ambiguous", "copy-rate", "copy-rate-handoff", "copy-ambiguous-rate",
            "copy-backoff", "copy-backoff-handoff", "copy-backoff-sidecar", "copy-ambiguous-backoff", "copy-video",
            "copy-invalidation", "copy-invalidation-noop", "copy-audio-lost", "copy-audio-rate", "copy-short-transcode-refusal",
            "copy-short-transcode-refusal-off", "copy-short-transcode-resume" })
        {
            await CheckAsync(owner, scenario);
            Program.Log("PASS: native seeks on " + scenario);
        }
    }

    private const int SegmentCount = 112;
    private const double PlaylistSeconds = SegmentCount * .512;

    private sealed class HeldRetryClock(TaskCompletionSource started) : TimeProvider
    {
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            // Signal only once the API has parsed the 503 and scheduled its retry.
            var timer = base.CreateTimer(callback, state, Timeout.InfiniteTimeSpan, period);
            started.TrySetResult();
            return timer;
        }
    }

    private static string CopyDecision(string origin, string scenario, int attempt, double position)
    {
        var video = scenario == "copy-video";
        var shortTranscode = scenario.StartsWith("copy-short-transcode-", StringComparison.Ordinal);
        var start = shortTranscode || scenario is "copy-short" or "copy-entire" || (scenario == "copy-load-handoff" && attempt == 0) ? 0d : 60d;
        if (scenario == "copy-audiobook" && attempt > 0) start = position;
        if (scenario == "copy-invalidation" && attempt > 0) start = 50;
        var replacement = scenario == "copy-load-handoff" && attempt == 1;
        var entire = scenario == "copy-entire";
        return JsonSerializer.Serialize(new
        {
            protocol_version = 3, outcome = "playable", session_id = "copy-session",
            playback_plan = new
            {
                plan_id = "copy-plan-" + attempt, plan_attempt_key = "synthetic-copy-" + attempt, session_id = "copy-session",
                effective_media_file_id = 42, delivery = shortTranscode ? "server_transcode_hls" : "server_remux_hls",
                stream = new { protocol = "hls", url = origin + (shortTranscode ? "/short.m3u8" : video ? "/video.m3u8" : replacement ? "/replacement.m3u8" : "/copy.m3u8") },
                timeline = new
                {
                    stream_origin_seconds = start, source_start_seconds = start, player_start_seconds = 0,
                    timeline_offset_seconds = start, can_seek_anywhere = entire || shortTranscode,
                    seek_window_start_seconds = entire || shortTranscode ? (double?)null : start,
                    seek_window_end_seconds = shortTranscode || scenario is "copy-growing" or "copy-entire" ? (double?)null : start + (video ? 50 : PlaylistSeconds),
                    seek_restoration = entire || shortTranscode ? "player_position" : "source_position",
                },
                source = new { duration_seconds = entire ? PlaylistSeconds : 120 },
                selected_tracks = new { audio = new { id = "file:42:audio:0", index = 0 } },
                subtitle = new { mode = "off", inventory = Array.Empty<object>() },
            },
        }, new JsonSerializerOptions { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull });
    }

    // One ten-second MPEG-1 GOP per TS segment. A 16x16 gray I-frame followed by
    // zero-motion P-frames keeps the fixture independent of an installed encoder.
    private static byte[] VideoSegment(int segment)
    {
        const int frames = 250; // 25 fps
        var bytes = new byte[(frames + 2) * 188];
        Array.Fill(bytes, (byte)0xff);
        void Table(int index, byte[] section)
        {
            var packet = bytes.AsSpan(index * 188, 188);
            packet[0] = 0x47;
            packet[1] = (byte)(index == 0 ? 0x40 : 0x50); // PAT, PMT on PID 0x1000
            packet[2] = packet[4] = 0;
            packet[3] = (byte)(0x10 | segment);
            section.CopyTo(packet[5..]);
            uint crc = uint.MaxValue;
            foreach (byte b in section)
            {
                crc ^= (uint)b << 24;
                for (int bit = 0; bit < 8; bit++)
                    crc = (crc << 1) ^ ((crc & 0x80000000) != 0 ? 0x04c11db7u : 0u);
            }
            BinaryPrimitives.WriteUInt32BigEndian(packet[(5 + section.Length)..], crc);
        }
        Table(0, Convert.FromHexString("00B00D0001C100000001F000"));
        Table(1, Convert.FromHexString("02B0120001C10000E100F00001E100F000"));
        for (int i = 0; i < frames; i++)
        {
            var frame = segment * frames + i;
            var pts = frame * 3600; // 90 kHz clock
            var packet = bytes.AsSpan((i + 2) * 188, 188);
            var picture = i == 0 ? Convert.FromHexString("000001B301001013FFFFE01800000100000FFFF8000001011394A52220")
                : new byte[] { 0, 0, 1, 0, (byte)(i >> 2), (byte)((i << 6) | 0x17), 0xff, 0xf8, 0x80, 0, 0, 1, 1, 0x12, 0x70 };
            // One PES per packet, with adaptation-field stuffing and PCR on video PID 0x100.
            var payload = 188 - 14 - picture.Length;
            packet[0] = 0x47; packet[1] = 0x41; packet[2] = 0; packet[3] = (byte)(0x30 | (frame & 15));
            packet[4] = (byte)(payload - 5); packet[5] = (byte)(i == 0 ? 0x50 : 0x10);
            BinaryPrimitives.WriteUInt32BigEndian(packet[6..], (uint)pts >> 1);
            packet[10] = 0x7e; packet[11] = 0;
            byte[] pes = [0, 0, 1, 0xe0, 0, (byte)(8 + picture.Length), 0x80, 0x80, 5,
                0x21, (byte)(pts >> 22), (byte)((pts >> 14) | 1), (byte)(pts >> 7), (byte)((pts << 1) | 1)];
            pes.CopyTo(packet[payload..]);
            picture.CopyTo(packet[(payload + 14)..]);
        }
        return bytes;
    }

    // 112 half-second segments of silent AAC-LC. All bytes are served on loopback.
    // The playlist is deliberately complete even in the legacy test. Only the
    // timeline in the server decision can authorize local copy seeks.
    private static async Task ServeCopyAsync(HttpListenerContext context, HeldMedia? media = null)
    {
        var path = context.Request.Url!.AbsolutePath;
        var playlist = path.EndsWith(".m3u8", StringComparison.Ordinal);
        var video = path.EndsWith(".ts", StringComparison.Ordinal);
        if (path == "/end.aac") context.Response.Headers["X-Silo-Last-Segment"] = "3";
        var bytes = path == "/end.aac" ? Array.Empty<byte>()
            : path == "/short.m3u8" ? Encoding.ASCII.GetBytes(
            "#EXTM3U\n#EXT-X-VERSION:3\n#EXT-X-TARGETDURATION:1\n#EXT-X-PLAYLIST-TYPE:VOD\n" +
            string.Concat(Enumerable.Range(0, 4).Select(i => $"#EXTINF:0.512,\n{i}.aac\n")) + "#EXTINF:0.512,\nend.aac\n#EXT-X-ENDLIST\n")
            : path == "/video.m3u8" ? Encoding.ASCII.GetBytes(
            "#EXTM3U\n#EXT-X-VERSION:3\n#EXT-X-TARGETDURATION:10\n#EXT-X-PLAYLIST-TYPE:VOD\n" +
            string.Concat(Enumerable.Range(0, 5).Select(i => $"#EXTINF:10.0,\n{i}.ts\n")) + "#EXT-X-ENDLIST\n")
            : video ? VideoSegment(int.Parse(Path.GetFileNameWithoutExtension(path), System.Globalization.CultureInfo.InvariantCulture))
            : playlist ? Encoding.ASCII.GetBytes(
            "#EXTM3U\n#EXT-X-VERSION:3\n#EXT-X-TARGETDURATION:1\n#EXT-X-PLAYLIST-TYPE:VOD\n#EXT-X-MEDIA-SEQUENCE:0\n" +
            string.Concat(Enumerable.Range(0, SegmentCount).Select(i => $"#EXTINF:0.512,\n{i}.aac\n")) + "#EXT-X-ENDLIST\n")
            : Enumerable.Repeat(new byte[] { 0xff, 0xf1, 0x4c, 0x80, 0x01, 0xbf, 0xfc, 0x21, 0x10, 0x04, 0x60, 0x8c, 0x1c }, 24)
                .SelectMany(packet => packet).ToArray();
        context.Response.ContentType = playlist ? "application/vnd.apple.mpegurl" : video ? "video/mp2t" : "audio/aac";
        context.Response.ContentLength64 = bytes.Length;
        if (path == "/3.aac" && media is { InterruptSegment: true } && context.Request.HttpMethod == "GET")
        {
            var half = bytes.Length / 2;
            context.Response.Headers["Accept-Ranges"] = "bytes";
            if (Interlocked.Increment(ref media.SegmentRequests) == 1)
            {
                await context.Response.OutputStream.WriteAsync(bytes.AsMemory(0, half));
                context.Response.Abort();
                return;
            }
            if (context.Request.Headers["Range"] == $"bytes={half}-")
            {
                context.Response.StatusCode = (int)HttpStatusCode.PartialContent;
                context.Response.Headers["Content-Range"] = $"bytes {half}-{bytes.Length - 1}/{bytes.Length}";
                context.Response.ContentLength64 = bytes.Length - half;
                bytes = bytes[half..];
                media.SegmentResumed.TrySetResult();
            }
        }
        if (context.Request.HttpMethod != "HEAD") await context.Response.OutputStream.WriteAsync(bytes);
        context.Response.Close();
    }

    private static async Task CheckCopyAsync(SiloApiClient api, PlayerService service, PlaybackManager manager, FileVersion version, MpvPlayer mpv,
        HeldMedia media, Wire wire, CancellationTokenSource lifetime, string scenario)
    {
        var session = manager.CurrentSession!;
        var start = session.TimelineOffsetSeconds;
        var prepare = (Task)Call(service, "PreparePlaybackTransportAsync", session, version, manager.StreamUrl, start, CancellationToken.None)!;
        await prepare;
        var prepared = prepare.GetType().GetProperty("Result")!.GetValue(prepare)!;
        Call(service, "ApplyPreparedTransport", prepared);
        var local = (string)prepared.GetType().GetProperty("LocalUrl")!.GetValue(prepared)!;
        Require(new Uri(local).IsLoopback, "The copy did not use the local HLS proxy.");
        var refusedMovie = scenario is "copy-short-transcode-refusal" or "copy-short-transcode-refusal-off";
        var owned = refusedMovie || scenario is "copy-rate-handoff" or "copy-refused-handoff" or "copy-backoff" or "copy-backoff-handoff" or "copy-backoff-sidecar" or "copy-audiobook"
            or "copy-invalidation" or "copy-invalidation-noop" or "copy-audio-lost" or "copy-audio-rate";
        if (owned) Call(service, "WireMpvEvents");
        var loaded = Signal();
        mpv.FileLoaded += () => loaded.TrySetResult();
        if (owned)
            Call(service, "BeginMpvLoad", prepared, true);
        else
        {
            if (scenario == "copy-short-transcode-resume")
            {
                media.InterruptSegment = true;
                mpv.SetProperty("loop-file", "no");
                mpv.Pause();
            }
            mpv.ConfigureNetworkBuffer(64, 16, 10, 1);
            mpv.LoadFile(local);
        }
        await loaded.Task.WaitAsync(TimeSpan.FromSeconds(10));
        if (owned) await Until(() => !service.IsLoading && Get(service, "_loadedMediaInitCts") == null,
            "The owned copy did not finish initialization.");
        mpv.Pause();
        if (scenario == "copy-short-transcode-resume")
        {
            mpv.Play();
            await media.SegmentResumed.Task.WaitAsync(TimeSpan.FromSeconds(6));
            await Until(() => mpv.GetPropertyFlag("eof-reached") && mpv.Position > 1.9,
                "mpv did not play all four 512 ms AAC segments after resuming the interrupted body.");
            Require((bool)Call(Get(service, "_hlsProxy")!, "HasConfirmedEndAt", local, mpv.Position)!,
                "The resumed final segment did not confirm the short transcode's end.");
            return;
        }
        if (refusedMovie)
        {
            mpv.SetProperty("loop-file", "no");
            mpv.SetProperty("keep-open", "yes");
            var off = scenario == "copy-short-transcode-refusal-off";
            if (off)
            {
                var captions = Path.Combine(Program.ResultDirectory, "short-transcode.srt");
                await File.WriteAllTextAsync(captions, "1\n00:00:00,000 --> 00:00:02,000\nCaption\n\n");
                Command(mpv, "sub-add", captions, "select");
                await Until(() => mpv.GetPropertyDouble("sid") > 0, "Could not select the outgoing captions.");
            }
            var ended = Signal();
            var savesAtEnd = -1;
            service.PlaybackEnded += () => { savesAtEnd = Volatile.Read(ref wire.SubtitleSaves); ended.TrySetResult(); };
            var change = service.SwitchAudioTrackAsync(1);
            try
            {
                await wire.FirstStarted.Task.WaitAsync(TimeSpan.FromSeconds(6));
                if (off)
                {
                    await service.SetSubtitleTrackAndPersistAsync(0, null);
                    Require(mpv.GetPropertyDouble("sid") > 0 && Get(service, "_pendingSubtitlePreferenceIndex") is -1,
                        "Off was not deferred during the audio replan.");
                }
                mpv.Play();
                await Until(() => mpv.GetPropertyFlag("eof-reached") && Get(service, "_suppressedEpisodeEnd") != null,
                    "The outgoing movie did not reach EOF during its audio replan.");
                Require(!ended.Task.IsCompleted && (bool)Call(service, "HasConfirmedHlsMediaEnd", mpv.Position)!,
                    "The confirmed short end was not held by the switch.");
            }
            finally { wire.ReleaseFirst.TrySetResult(); }
            if (off)
            {
                try
                {
                    await wire.SubtitleSaveStarted.Task.WaitAsync(TimeSpan.FromSeconds(6));
                    Require(!ended.Task.IsCompleted && service.State != PlayerState.Idle && mpv.GetPropertyDouble("sid") <= 0,
                        "The movie did not wait for the applied Off preference to save.");
                }
                finally { wire.ReleaseSubtitleSave.TrySetResult(); }
            }
            await change.WaitAsync(TimeSpan.FromSeconds(6));
            await ended.Task.WaitAsync(TimeSpan.FromSeconds(6));
            if (off) Require(savesAtEnd == 1, "The deferred Off preference was not saved once before playback ended.");
            await Until(() => service.State == PlayerState.Idle, "The refused switch stranded the movie at EOF.");
            Require(wire.Positions.Count == 1, "A confirmed movie end started recovery.");
            return;
        }
        await Until(() => mpv.IsPaused && mpv.Duration > 30, "The complete fixture playlist was not loaded.");
        if (scenario is "copy-invalidation" or "copy-invalidation-noop")
        {
            var stale = scenario == "copy-invalidation-noop";
            // A stale notice waits for the manager gate but sends no request.
            var guard = (SemaphoreSlim)Get(manager, "_replanGuard")!;
            if (stale) await guard.WaitAsync();
            Task invalidation;
            try
            {
                invalidation = (Task)Call(service, "HandlePlanInvalidationAsync",
                    new PlaybackPlanInvalidation(stale ? "previous-plan" : session.PlanId!, "playback_interrupted"))!;
                if (!stale) await wire.FirstStarted.Task.WaitAsync(TimeSpan.FromSeconds(6));
                Require(!service.CanSeekRoomTargetLocally(95), "The outgoing copy was available during invalidation.");
                service.SeekTo(80);
                service.SeekTo(95);
            }
            finally
            {
                if (stale) guard.Release();
                wire.ReleaseFirst.TrySetResult();
            }
            await invalidation.WaitAsync(TimeSpan.FromSeconds(6));
            var expected = stale ? 35 : 45; // The replacement has a different timeline origin.
            await Until(() => !service.IsLoading && Get(service, "_seekRestartCts") == null && mpv.IsPaused &&
                Math.Abs(mpv.Position - expected) < .6, "Invalidation lost the latest source seek or pause intent.");
            Require(wire.Positions.Count == (stale ? 0 : 1) && service.CanSeekRoomTargetLocally(95),
                "The invalidation handoff unnecessarily reanchored or lost the copy.");
            return;
        }
        if (scenario is "copy-audio-lost" or "copy-audio-rate")
        {
            wire.ReleaseFirst.TrySetResult();
            await service.SwitchAudioTrackAsync(1).WaitAsync(TimeSpan.FromSeconds(6));
            var refused = scenario == "copy-audio-rate";
            Require(ReferenceEquals(session, manager.CurrentSession) && wire.Positions.Count == (refused ? 1 : 3) &&
                !mpv.IsPositionCached(51), "The audio failure did not leave an uncached outgoing target.");
            Require(service.CanSeekRoomTargetLocally(111) == refused, "Incorrect copy authority after audio replan.");
            service.SeekTo(111);
            if (refused)
            {
                await Until(() => Math.Abs(mpv.Position - 51) < .6, "The refused audio switch lost the local seek.");
                Require(wire.Positions.Count == 1, "Definitive audio refusal forced a reanchor.");
            }
            else
            {
                await Until(() => wire.Positions.Count == 4 && wire.Positions.Last() == 111 && Get(service, "_seekRestartCts") == null,
                    "The seek used the copy retired by an unacknowledged audio switch.");
                Require(!service.CanSeekRoomTargetLocally(111), "A later refusal revived the retired copy.");
            }
            return;
        }
        if (scenario == "copy-timeout")
        {
            wire.ReleaseFirst.TrySetResult();
            service.SeekTo(42);
            await Until(() => wire.Positions.Count == 3 && Get(service, "_seekRestartCts") == null,
                "The timed-out replan did not exhaust its retries.");
            Require(!service.IsLoading && !service.IsSwitchingContent && !service.CanSeekRoomTargetLocally(80),
                "The timeout stranded the player or revived an uncertain copy.");
            service.SeekTo(80);
            await Until(() => wire.Positions.SequenceEqual([42d, 42d, 42d, 80d]) && Get(service, "_seekRestartCts") == null,
                "The next seek did not replan after the timeout.");
            return;
        }
        if (scenario == "copy-audiobook")
        {
            wire.ReleaseFirst.TrySetResult();
            service.SeekTo(650);
            await wire.FirstStarted.Task.WaitAsync(TimeSpan.FromSeconds(6));
            Require(wire.Positions.SequenceEqual([50d]), "Reanchor did not use the active part's file-local position.");
            await Until(() => !service.IsLoading && !service.IsSwitchingContent && Math.Abs(service.Position - 650) < .6 && mpv.IsPaused,
                "The reloaded part did not restore the absolute book position and pause state.");
            return;
        }
        if (scenario == "copy-video")
        {
            // Simulate subtitle attachment displacing the paused frame back to the start.
            await Until(() => mpv.GetPropertyDouble("width") == 16 && mpv.Position < 1, "The sparse-keyframe video did not open.");
            var restored = Signal();
            mpv.PlaybackRestarted += () => restored.TrySetResult();
            Call(service, "RestorePlaybackStateAfterSubtitleChange", true, 65d, true);
            await restored.Task.WaitAsync(TimeSpan.FromSeconds(6));
            await Until(() => !service.IsNativeSeeking && Math.Abs(start + mpv.Position - 65) < .1,
                "Subtitle restoration landed on a keyframe instead of the captured source position.");
            Require(wire.Positions.IsEmpty && mpv.IsPaused, "Video restoration replanned or lost pause intent.");
            return;
        }
        if (scenario == "copy-load-handoff")
        {
            // The first owned load announces synchronously after loadfile, before
            // the initiating seek releases the gate. Keep its manifest unopened.
            Call(service, "WireMpvEvents");
            service.SessionStarted += _ => service.SeekTo(80);
            var late = false;
            service.PositionChanged += position =>
            {
                if (!late && service.IsLoading && Math.Abs(position - 80) < .01)
                {
                    late = true;
                    service.SeekTo(82);
                }
            };
            wire.ReleaseFirst.TrySetResult();
            service.SeekTo(60);
            try
            {
                await media.ReplacementStarted.Task.WaitAsync(TimeSpan.FromSeconds(6));
                await Until(() => Get(service, "_seekRestartCts") == null, "The successor did not hand off its target.");
                Require(service.IsLoading && service.IsSwitchingContent && Get(service, "_fileLoadTimeoutCts") != null &&
                    !service.CanSeekRoomTargetLocally(80), "The successor released an unopened copy's busy state.");
            }
            finally { media.ReleaseReplacement.TrySetResult(); }
            await Until(() => late && !service.IsLoading && mpv.IsPaused && Math.Abs(mpv.Position - 22) < .6,
                "FILE_LOADED overwrote a newer seek during position restoration.");
            Require(wire.Positions.SequenceEqual([60d]), "The successor unnecessarily replaced the opening copy.");
            return;
        }
        if (scenario is "copy-rate-handoff" or "copy-refused-handoff")
        {
            // Supersede synchronously as the classified exception crosses an await,
            // before the restart owner can handle it and release the gate.
            var queued = 0;
            void OnRefusal(object? sender, System.Runtime.ExceptionServices.FirstChanceExceptionEventArgs args)
            {
                var classified = scenario == "copy-rate-handoff"
                    ? args.Exception is ApiException { StatusCode: 429, ReplanPreservedTransport: true }
                    : args.Exception is PlaybackPlanTerminalException { ReplanPreservedTransport: true };
                if (classified && Interlocked.Exchange(ref queued, 1) == 0)
                {
                    Set(service, "_interruptedEpisodeEnd", Call(service, "CaptureEpisodeEnd", "refused-copy"));
                    service.SeekTo(80);
                }
            }
            AppDomain.CurrentDomain.FirstChanceException += OnRefusal;
            try
            {
                wire.ReleaseFirst.TrySetResult();
                service.SeekTo(42);
                await Until(() => Volatile.Read(ref queued) == 1 && Get(service, "_seekRestartCts") == null &&
                    !service.IsLoading && Math.Abs(mpv.Position - 20) < .6, "The successor missed the classified refusal handoff.");
            }
            finally { AppDomain.CurrentDomain.FirstChanceException -= OnRefusal; }
            Require(wire.Positions.SequenceEqual([42d]) && mpv.IsPaused && service.CanSeekRoomTargetLocally(80),
                "A successor queued during a confirmed refusal replanned or lost the copy.");
            Require(Get(service, "_interruptedEpisodeEnd") == null, "A successful local seek retained the old episode end.");
            return;
        }
        if (scenario == "copy-backoff-sidecar")
        {
            var track = new SubtitleTrackInfo { Index = 0, MediaFileId = 42, TrackId = "file:42:subtitle:0", Language = "en",
                Source = "external", Codec = "webvtt", Url = media.Origin + "/api/v2/stream/copy-session/subtitles/0.vtt?file_id=42" };
            session.SubtitleUrls.Add(track);
            wire.ReleaseFirst.TrySetResult();
            service.SeekTo(42);
            await wire.BackoffStarted.Task.WaitAsync(TimeSpan.FromSeconds(6));
            await service.SetSubtitleTrackAndPersistAsync(1, track.Language, track);
            api.InvalidateAccessContext();
            try
            {
                service.SeekTo(80);
                await media.SidecarStarted.Task.WaitAsync(TimeSpan.FromSeconds(6));
                var preference = Get(service, "_pendingSubtitlePreferenceOwner")!;
                service.SeekTo(40);
                await wire.SecondStarted.Task.WaitAsync(TimeSpan.FromSeconds(6));
                media.ReleaseSidecar.TrySetResult();
                await Until(() => preference.GetType().GetProperty("NeedsDeferredExecution")!.GetValue(preference) is true,
                    "The interrupted sidecar selection was not returned to the pending slot.");
            }
            finally { media.ReleaseSidecar.TrySetResult(); wire.ReleaseSecond.TrySetResult(); }
            await Until(() => !service.IsLoading && mpv.GetPropertyDouble("sid") > 0 &&
                Get(service, "_pendingSubtitlePreferenceOwner") == null && wire.SubtitleSaves == 1,
                "The refused seek did not finish the interrupted subtitle selection.");
            Require(wire.Positions.SequenceEqual([42d, 40d]) && mpv.GetSubtitleTrackIds(externalOnly: true).Count == 1 &&
                ReferenceEquals(Get(service, "_executedSubtitleTrack"), track), "The deferred sidecar was not applied exactly once.");
            return;
        }
        if (scenario is "copy-refused" or "copy-dependency" or "copy-ambiguous" or "copy-rate" or "copy-ambiguous-rate" or
            "copy-backoff" or "copy-backoff-handoff" or "copy-ambiguous-backoff")
        {
            await Until(() => service.IsRoomTargetBuffered(64), "The room target was not cached before the refusal.");
            if (scenario is "copy-ambiguous" or "copy-ambiguous-rate")
                await Until(() => service.IsRoomRangeBuffered(61, 64), "The room range was not cached before the replan.");
            wire.ReleaseFirst.TrySetResult();
            service.SeekTo(42);
            await wire.FirstStarted.Task.WaitAsync(TimeSpan.FromSeconds(6));
            if (scenario is "copy-backoff" or "copy-backoff-handoff" or "copy-ambiguous-backoff")
            {
                await wire.BackoffStarted.Task.WaitAsync(TimeSpan.FromSeconds(6));
                if (scenario == "copy-backoff-handoff")
                {
                    // Wait ahead of B so C arrives after A restores the copy but before B can run.
                    var gate = (SemaphoreSlim)Get(service, "_transportRestartGate")!;
                    var handoff = gate.WaitAsync(TimeSpan.FromSeconds(6));
                    service.SeekTo(80);
                    Require(await handoff, "The canceled seek never released the restart gate.");
                    try
                    {
                        Require(Get(service, "_invalidatedCopyPlan") == null && Get(service, "_seekRestartCts") != null,
                            "The intermediate seek did not own a restored copy.");
                        service.SeekTo(85);
                    }
                    finally { gate.Release(); }
                    await Until(() => Get(service, "_seekRestartCts") == null && !service.IsLoading && Math.Abs(mpv.Position - 25) < .6,
                        "The third seek missed the restored copy window.");
                    Require(wire.Positions.SequenceEqual([42d]) && mpv.IsPaused && service.CanSeekRoomTargetLocally(85),
                        "The third seek replanned or lost pause intent during handoff.");
                    return;
                }
                if (scenario == "copy-backoff")
                {
                    var captions = Path.Combine(Program.ResultDirectory, "copy-backoff.srt");
                    await File.WriteAllTextAsync(captions, "1\n00:00:00,000 --> 00:00:50,000\nCaption\n\n");
                    Command(mpv, "sub-add", captions, "select");
                    await Until(() => mpv.GetPropertyDouble("sid") > 0, "Could not select the outgoing captions.");
                    await service.SetSubtitleTrackAndPersistAsync(0, null);
                    Require(mpv.GetPropertyDouble("sid") > 0 && Get(service, "_pendingSubtitlePreferenceIndex") is -1 &&
                        Get(service, "_pendingSubtitlePreferenceOwner") != null, "Off was not deferred during backoff.");
                }
                service.SeekTo(80);
                await Until(() => Get(service, "_seekRestartCts") == null && !service.IsLoading, "Superseding seek did not retire.");
                if (scenario == "copy-ambiguous-backoff")
                {
                    Require(wire.Positions.SequenceEqual([42d, 42d, 80d]) && !service.CanSeekRoomTargetLocally(80),
                        "Canceling backoff revived a copy after a lost delivery.");
                    return;
                }
                await Until(() => Math.Abs(mpv.Position - 20) < .6, "The superseding seek missed its local target.");
                await Until(() => mpv.GetPropertyDouble("sid") <= 0 && Get(service, "_pendingSubtitlePreferenceIndex") == null &&
                    Get(service, "_pendingSubtitlePreferenceOwner") == null, "Local fallback stranded the deferred Off selection.");
                Require(wire.Positions.SequenceEqual([42d]) && mpv.IsPaused && service.CanSeekRoomTargetLocally(80),
                    "Canceling safe backoff lost the copy window or pause intent.");
                return;
            }
            await Until(() => Get(service, "_seekRestartCts") == null, "The refused reanchor did not retire.");
            var deliveries = scenario switch { "copy-refused" or "copy-rate" => 1, "copy-ambiguous-rate" => 2, _ => 3 };
            Require(wire.Positions.SequenceEqual(Enumerable.Repeat(42d, deliveries)), "Unexpected reanchor deliveries.");
            if (scenario is "copy-ambiguous" or "copy-ambiguous-rate")
            {
                Require(!service.IsRoomTargetBuffered(64) && !service.CanSeekRoomTargetLocally(80),
                    "HTTP refusals revived a copy after a lost replan response.");
                Require(!service.IsRoomRangeBuffered(61, 64), "An invalidated copy still reported the room range as buffered.");
                return;
            }
            Require(service.IsRoomTargetBuffered(64) && service.CanSeekRoomTargetLocally(80),
                "A definitive refusal invalidated the loaded copy.");
            service.SeekTo(80);
            await Until(() => Math.Abs(mpv.Position - 20) < .6, "The seek after refusal missed its local target.");
            Require(wire.Positions.Count == deliveries && mpv.IsPaused, "A refused seek triggered another replan or lost pause.");
            return;
        }
        var growing = scenario == "copy-growing";
        if (growing)
        {
            await Until(() => mpv.GetPropertyDouble("demuxer-cache-duration") >= 5,
                "The fixture did not buffer the pre-roll target.");
            Program.Log($"TRACE: buffered {mpv.GetPropertyDouble("demuxer-cache-duration"):F1}s, " +
                $"indexed end {mpv.GetPropertyDouble("demuxer-cache-state/seekable-ranges/0/end"):F1}s, " +
                $"range contains 4s: {mpv.IsPositionCached(4)}.");
            await Until(() => mpv.IsPositionCached(4), "The growing plan had no cached keyframe pre-roll.");
            Require(service.IsRoomTargetBuffered(start + 4) && service.CanSeekRoomTargetLocally(start + 4),
                "A growing playlist lost local room correction inside the cache.");
            service.SeekRoomTarget(start + 4);
            await Until(() => Math.Abs(mpv.Position - 4) < .6, "Room pre-roll correction missed its cached target.");
            Require(wire.Positions.IsEmpty && mpv.IsPaused, "Room pre-roll caused a replan or lost pause intent.");
        }
        else
        {
            Require(service.CanSeekRoomTargetLocally(start + 14), "Unexpected room seek authority.");
            bool RequestedTarget() => Enumerable.Range(96, 6).Any(media.WasStarted);
            Require(!mpv.IsPositionCached(51) && !RequestedTarget(), "The test seek was already buffered.");
            service.SeekTo(start + 51);
            await Until(() => RequestedTarget() && Math.Abs(mpv.Position - 51) < .6,
                "The local seek did not fetch the remote target segment through the HLS proxy.");
            service.SeekTo(start + 6);
            await Until(() => Math.Abs(mpv.Position - 6) < .6, "User seek missed the playlist position.");
            service.SeekRoomTarget(start + 14);
            await Until(() => Math.Abs(mpv.Position - 14) < .6, "Room seek missed the playlist position.");
            Call(service, "RestorePlaybackStateAfterSubtitleChange", true, start + 20, true);
            await Until(() => Math.Abs(mpv.Position - 20) < .8, "Subtitle restoration missed the playlist position.");
            Require(wire.Positions.IsEmpty && mpv.IsPaused, "A local seek replanned or lost pause intent.");
        }
        if (scenario == "copy-entire") return;
        var target = scenario switch { "copy-resumed" => 42d, "copy-short" => 75d, _ => start + 51 };
        Require(!service.CanSeekRoomTargetLocally(target), "A room seek escaped the advertised bounds.");
        try
        {
            service.SeekTo(target);
            await wire.FirstStarted.Task.WaitAsync(TimeSpan.FromSeconds(6));
            Require(wire.Positions.SequenceEqual([target]), "Out-of-window seek must send one canonical reanchor.");
            if (!growing)
            {
                Require(!service.CanSeekRoomTargetLocally(start + 6) && !service.IsRoomTargetBuffered(start + 6),
                    "A pending seek let the room use the outgoing playlist.");
                // The first request may commit remotely even when the second request cancels it.
                // Refuse the second request. A later correction must still ask for a current transport.
                if (scenario == "copy-resumed") service.SeekTo(start + 6);
                else Call(service, "RestorePlaybackStateAfterSubtitleChange", true, start + 6, true);
                wire.ReleaseFirst.TrySetResult();
                await Until(() => wire.Positions.Count == 2 && Get(service, "_seekRestartCts") == null,
                    "The held replan was not superseded by a second in-window seek.");
                Require(!service.CanSeekRoomTargetLocally(start + 8), "A refused successor revived the old window.");
                if (scenario == "copy-resumed") Call(service, "RestorePlaybackStateAfterSubtitleChange", true, start + 8, true);
                else service.SeekRoomTarget(start + 8);
                await Until(() => wire.Positions.Count == 3 && Get(service, "_seekRestartCts") == null,
                    "The stale playlist was used after overlapping replans.");
                Require(wire.Positions.SequenceEqual([target, start + 6, start + 8]),
                    "Overlapping seek changed a source position.");
                Require(!service.CanSeekRoomTargetLocally(start + 8), "A later refusal cleared an ambiguous invalidation.");
            }
        }
        finally
        {
            lifetime.Cancel();
            wire.ReleaseFirst.TrySetResult();
            await Until(() => Get(service, "_seekRestartCts") == null, "Seek did not retire.");
        }
    }
}
