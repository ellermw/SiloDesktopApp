using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.UI.Xaml;
using SiloPlayer.Core.Models.Playback;
using SiloPlayer.Core.Services;
using SiloPlayer.Player;
using SiloPlayer.Services;

internal static partial class ActualTransportReloadNativeFixture
{
    internal static async Task PlannedCopiesAsync(Window owner)
    {
        foreach (var scenario in new[] { "copy-resumed", "copy-short", "copy-entire", "copy-growing" })
        {
            await CheckAsync(owner, scenario);
            Program.Log("PASS: native seeks on " + scenario);
        }
    }

    private const int SegmentCount = 112;
    private const double PlaylistSeconds = SegmentCount * .512;

    private static string CopyDecision(string origin, string scenario, int attempt)
    {
        var start = scenario is "copy-resumed" or "copy-growing" ? 60d : 0d;
        var entire = scenario == "copy-entire";
        return JsonSerializer.Serialize(new
        {
            protocol_version = 3, outcome = "playable", session_id = "copy-session",
            playback_plan = new
            {
                plan_id = "copy-plan-" + attempt, plan_attempt_key = "synthetic-copy-" + attempt, session_id = "copy-session",
                effective_media_file_id = 42, delivery = "server_remux_hls",
                stream = new { protocol = "hls", url = origin + "/copy.m3u8" },
                timeline = new
                {
                    stream_origin_seconds = start, source_start_seconds = start, player_start_seconds = 0,
                    timeline_offset_seconds = start, can_seek_anywhere = entire,
                    seek_window_start_seconds = entire ? (double?)null : start,
                    seek_window_end_seconds = scenario is "copy-growing" or "copy-entire" ? (double?)null : start + PlaylistSeconds,
                    seek_restoration = entire ? "player_position" : "source_position",
                },
                source = new { duration_seconds = entire ? PlaylistSeconds : 120 },
                selected_tracks = new { audio = new { id = "file:42:audio:0", index = 0 } },
                subtitle = new { mode = "off", inventory = Array.Empty<object>() },
            },
        }, new JsonSerializerOptions { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull });
    }

    // 112 half-second segments of silent AAC-LC. All bytes are served on loopback.
    // The playlist is deliberately complete even in the legacy test. Only the
    // timeline in the server decision can authorize local copy seeks.
    private static async Task ServeCopyAsync(HttpListenerContext context)
    {
        var playlist = context.Request.Url!.AbsolutePath.EndsWith(".m3u8", StringComparison.Ordinal);
        var bytes = playlist ? Encoding.ASCII.GetBytes(
            "#EXTM3U\n#EXT-X-VERSION:3\n#EXT-X-TARGETDURATION:1\n#EXT-X-PLAYLIST-TYPE:VOD\n#EXT-X-MEDIA-SEQUENCE:0\n" +
            string.Concat(Enumerable.Range(0, SegmentCount).Select(i => $"#EXTINF:0.512,\n{i}.aac\n")) + "#EXT-X-ENDLIST\n")
            : Enumerable.Repeat(new byte[] { 0xff, 0xf1, 0x4c, 0x80, 0x01, 0xbf, 0xfc, 0x21, 0x10, 0x04, 0x60, 0x8c, 0x1c }, 24)
                .SelectMany(packet => packet).ToArray();
        context.Response.ContentType = playlist ? "application/vnd.apple.mpegurl" : "audio/aac";
        context.Response.ContentLength64 = bytes.Length;
        if (context.Request.HttpMethod != "HEAD") await context.Response.OutputStream.WriteAsync(bytes);
        context.Response.Close();
    }

    private static async Task CheckCopyAsync(PlayerService service, PlaybackManager manager, FileVersion version, MpvPlayer mpv,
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
        var loaded = Signal();
        mpv.FileLoaded += () => loaded.TrySetResult();
        mpv.ConfigureNetworkBuffer(64, 16, 10, 1);
        mpv.LoadFile(local);
        await loaded.Task.WaitAsync(TimeSpan.FromSeconds(10));
        mpv.Pause();
        await Until(() => mpv.IsPaused && mpv.Duration > 30, "The complete fixture playlist was not loaded.");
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
