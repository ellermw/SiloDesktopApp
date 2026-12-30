using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Text.Json;

// Channels made from the library: what they have on, and the playback of the files behind it.
internal sealed partial class LiveTvPlaybackServer
{
    /// <summary>One program of a scheduled channel: a file of the library from its start, in a slot that may be longer.</summary>
    internal sealed record Showing(string Id, int File, string Title, DateTimeOffset From, DateTimeOffset To);

    private const int FilmHeight = 352;
    private readonly ConcurrentDictionary<int, (byte[] Bytes, double Seconds)> _films = new();
    private readonly ConcurrentDictionary<string, (int File, bool Over)> _plays = new();
    private int _plansMade;

    /// <summary>What a start is answered with in place of a plan: the reason, and whether it may work later. Null: with a plan.</summary>
    internal volatile Func<(string Reason, bool Retryable)?>? RefusePlay;
    internal ConcurrentQueue<JsonElement> PlayStarts { get; } = new();
    internal int UseAlternateForNextStart;
    internal int SingleVersionFile;
    /// <summary>The playback sessions that have not been stopped.</summary>
    internal int Playing => _plays.Count(play => !play.Value.Over);
    /// <summary>A start came while another session still ran, as an account with one stream refuses.</summary>
    internal volatile bool Overlapped;

    /// <summary>Makes a file of this length for the library.</summary>
    internal void AddFilm(int file, double seconds, double hue)
    {
        const int pictures = 50;
        var encoder = new LiveTvTransportStream(640, FilmHeight, hue);
        using var film = new MemoryStream();
        for (var at = 0; at < seconds / SegmentSeconds; at++) film.Write(encoder.Segment(ClockStart + (long)at * pictures * LiveTvTransportStream.PictureTicks, pictures));
        _films[file] = (film.ToArray(), seconds);
    }

    private static Showing? OnAir(Channel channel, int later)
    {
        var now = DateTimeOffset.UtcNow;
        lock (channel.Schedule!) return channel.Schedule.Where(showing => showing.To > now).OrderBy(showing => showing.From).Skip(later).FirstOrDefault(showing => later > 0 || showing.From <= now);
    }

    private static object? Scheduled(Channel channel, int later) => OnAir(channel, later) is { } showing ? new
    {
        id = showing.Id, channel_id = channel.Id, start_at = showing.From, end_at = showing.To, title = showing.Title, subtitle = (string?)null,
        year = 1987, kind = "movie", media_item_id = "film-" + showing.File, listing = "schedule", is_live = false, is_new = false,
    } : null;

    private static object TuneOf(Channel channel)
    {
        var now = DateTimeOffset.UtcNow;
        return OnAir(channel, 0) is { } showing
            ? new
            {
                status = "on_air", mode = "scheduled", server_time = now, lineup_revision = "lineup-1", file_id = showing.File.ToString(CultureInfo.InvariantCulture), media_item_id = "film-" + showing.File,
                start_position_seconds = (now - showing.From).TotalSeconds, slot_end_at = showing.To, program = Scheduled(channel, 0),
            }
            : new { status = "unavailable", mode = "scheduled", server_time = now, lineup_revision = "lineup-1", reason = "no_program", retry_after_seconds = 1 };
    }

    private async Task<bool> LibraryAsync(HttpListenerContext context, Call call, string[] parts)
    {
        if (parts is ["api", "v2", "watch", var item] && item.StartsWith("film-", StringComparison.Ordinal))
        {
            var file = int.Parse(item.AsSpan(5), CultureInfo.InvariantCulture);
            await JsonAsync(context, 200, new
            {
                content_id = item, type = "movie", title = "A Title Of The Library", year = 1987, effective_subtitle_mode = "off", effective_subtitle_language = "",
                user_data = new { position_seconds = 7, duration_seconds = _films[file].Seconds, played = false },
                // When the shorter copy is scheduled, prefer its lower-resolution sibling first.
                versions = file == 1041 ? new[] { Version(41, _films[41].Seconds), Version(file, _films[file].Seconds), Version(43, _films[43].Seconds) }
                    : file == SingleVersionFile ? new[] { Version(file, _films[file].Seconds) }
                    : new[] { Version(file, _films[file].Seconds), Version(file + 1000, _films.TryGetValue(file + 1000, out var alternate)
                        ? alternate.Seconds : _films[file].Seconds) },
            });
            return true;
        }
        if (call is { Method: "POST", Path: "/api/v2/playback/start" })
        {
            using var body = JsonDocument.Parse(call.Body);
            var asked = body.RootElement.Clone();
            PlayStarts.Enqueue(asked);
            if (RefusePlay?.Invoke() is { } refusal)
            {
                await JsonAsync(context, 200, new { protocol_version = 3, outcome = "adaptation_unavailable", terminal = new { reason = refusal.Reason, message = "For the log.", retryable = refusal.Retryable } });
                return true;
            }
            if (Playing > 0 || Started.LastOrDefault() is { EndReason: null })
            {
                Overlapped = true;
                if (SingleStream)
                {
                    await JsonAsync(context, 200, new { protocol_version = 3, outcome = "adaptation_unavailable", terminal = new { reason = "stream_limit_reached", retryable = true } });
                    return true;
                }
            }
            var requestedFile = int.Parse(asked.GetProperty("file_id").GetString()!, CultureInfo.InvariantCulture);
            var alternateFile = Interlocked.Exchange(ref UseAlternateForNextStart, 0);
            var file = alternateFile != 0 && asked.GetProperty("allow_alternate_versions").GetBoolean() ? alternateFile : requestedFile;
            var id = Guid.NewGuid().ToString();
            var plan = Interlocked.Increment(ref _plansMade);
            var from = asked.TryGetProperty("start_position", out var position) ? position.GetDouble() : 7;
            from = Math.Max(0, from + _films[file].Seconds - _films[requestedFile].Seconds);
            _plays[id] = (file, false);
            await JsonAsync(context, 200, new
            {
                protocol_version = 3, outcome = "playable", session_id = id,
                playback_plan = new
                {
                    protocol_version = 3, plan_id = "plan:" + plan, plan_attempt_key = "v3:" + plan, session_id = id, delivery = "original_http",
                    requested_media_file_id = requestedFile.ToString(CultureInfo.InvariantCulture), effective_media_file_id = file.ToString(CultureInfo.InvariantCulture),
                    stream = new { url = "/api/v2/stream/" + id, protocol = "http_progressive", container = "ts", mime_type = "video/mp2t", header_refresh = "none" },
                    timeline = new { source_start_seconds = from, stream_origin_seconds = 0, player_start_seconds = from, timeline_offset_seconds = 0, can_seek_anywhere = true, seek_restoration = "player_position" },
                    source = new { media_file_id = file.ToString(CultureInfo.InvariantCulture), duration_seconds = _films[file].Seconds, height = FilmHeight, bitrate_kbps = 1600, video_codec = "h264", audio_codec = "aac" },
                    effective_recipe = new { video_codec = "h264", audio_codec = "aac", width = 640, height = FilmHeight, bitrate_kbps = 1600 },
                    selected_tracks = new { audio = new { id = $"file:{file}:audio:0", index = 0 } },
                    subtitle = new { mode = "off", inventory = Array.Empty<object>() },
                    available_qualities = new object[] { new { label = "original", preserves_source = true, height = FilmHeight, bitrate_kbps = 1600 }, new { label = "240p", height = 240, bitrate_kbps = 700 } },
                    degradation_warnings = Array.Empty<object>(),
                },
            });
            return true;
        }
        if (parts is ["api", "v2", "playback", var play, ..] && _plays.TryGetValue(play, out var known))
        {
            if (call.Method == "DELETE") _plays[play] = known with { Over = true };
            await JsonAsync(context, 200, new { outcome = call.Method == "DELETE" ? "stopped" : "applied" });
            return true;
        }
        return false;
    }

    private static object Version(int file, double seconds) => new
    {
        file_id = file, duration = seconds, resolution = file > 1000 ? "1080p" : "480p", container = "ts", codec_video = "h264", codec_audio = "aac", bitrate = 1600,
        intro = new { start = 0, end = seconds - 1 },
        chapters = new[] { new { index = 0, title = "Opening", start_seconds = 0d, end_seconds = seconds / 3 }, new { index = 1, title = "The Crossing", start_seconds = seconds / 3, end_seconds = seconds } },
        audio_tracks = new[] { new { index = 0, language = "en", codec = "aac", channels = 2 } },
    };

    /// <summary>A file by ranges, as a media node sends one.</summary>
    private async Task FilmAsync(HttpListenerContext context, string session)
    {
        if (!_plays.TryGetValue(session, out var play)) { await ProblemAsync(context, 404, "not_found"); return; }
        var film = _films[play.File].Bytes;
        var (from, to) = (0L, film.Length - 1L);
        var asked = context.Request.Headers["Range"];
        if (asked?.StartsWith("bytes=", StringComparison.Ordinal) == true)
        {
            var ends = asked[6..].Split('-');
            if (ends[0].Length > 0) from = long.Parse(ends[0], CultureInfo.InvariantCulture);
            if (ends[1].Length > 0) to = Math.Min(to, long.Parse(ends[1], CultureInfo.InvariantCulture));
            if (from > to)
            {
                context.Response.AddHeader("Content-Range", $"bytes */{film.Length}");
                await SendAsync(context, 416, null, []);
                return;
            }
        }
        context.Response.StatusCode = asked == null ? 200 : 206;
        context.Response.ContentType = "video/mp2t";
        context.Response.AddHeader("Accept-Ranges", "bytes");
        if (asked != null) context.Response.AddHeader("Content-Range", $"bytes {from}-{to}/{film.Length}");
        context.Response.ContentLength64 = to - from + 1;
        if (context.Request.HttpMethod != "HEAD") await context.Response.OutputStream.WriteAsync(film.AsMemory((int)from, (int)(to - from + 1)), _stop.Token);
        context.Response.Close();
    }
}
