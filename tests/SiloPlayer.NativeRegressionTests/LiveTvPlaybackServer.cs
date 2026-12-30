using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

/// <summary>
/// A Silo Server with live channels, on this machine's loopback: the lineup, the tune, the sessions and
/// their HLS as the server gives them, with a stream made by <see cref="LiveTvTransportStream"/>. The
/// fixture makes a source drop out, change its shape, end or hang.
/// </summary>
internal sealed partial class LiveTvPlaybackServer : IDisposable
{
    /// <summary>What every stream address has in its path: it is the grant to play it.</summary>
    internal const string GrantPrefix = "livegrant";
    internal const string Installation = "11111111-1111-4111-8111-111111111111";
    internal const double SegmentSeconds = 2;
    private const int Pictures = 50;
    // Where an encoder's clock begins.
    private const long ClockStart = 126_000;
    // What a channel without rewind keeps.
    private const int Listed = 12;

    internal sealed record Call(string Method, string Path, string Query, string Body)
    {
        public override string ToString() => $"{Method} {Path}";
    }

    internal sealed class Channel(string id, string name, string number, string color, double hue)
    {
        internal string Id { get; } = id;
        internal string Name { get; } = name;
        internal string Number { get; } = number;
        internal string Color { get; } = color;
        internal double Hue { get; } = hue;
        internal (int Width, int Height) Size { get; set; } = (640, 352);
        internal bool Favorite { get; set; }
        internal string? Program { get; init; }
        /// <summary>What a channel made from the library has on, one after another; null for a live one.</summary>
        internal List<Showing>? Schedule { get; init; }
        internal string? Group { get; init; }
        internal bool HasLogo { get; init; }
        /// <summary>The on_screen_logo the channel is set to show over its picture, as the server writes it.</summary>
        internal object? ScreenLogo { get; set; }
        /// <summary>Makes the captions inside its pictures, and the services the server has found in them.</summary>
        internal Func<LiveTvCaptions>? Captions { get; init; }
        internal string[] CaptionServices { get; set; } = [];
        /// <summary>Why nobody can play it, as the server says it in the lists.</summary>
        internal string? Unplayable { get; init; }
        /// <summary>How far back a viewer may go, in seconds.</summary>
        internal double Rewind { get; init; }
        /// <summary>The seconds it holds as it is opened; all that it keeps unless this says otherwise.</summary>
        internal double? Held { get; init; }
        /// <summary>How long its source takes to open.</summary>
        internal double OpensIn { get; set; }
        internal bool Hangs { get; init; }
        /// <summary>The session's playback member: what the server says it does with the stream. Absent until set.</summary>
        internal object? Playback { get; set; }
        /// <summary>The problem every start is answered with: its status, type and code.</summary>
        internal (int Status, string Type, string? Code)? Refusal { get; set; }
        /// <summary>What its source sends, when that is HEVC: a player that takes it is given it, and any other the H.264.</summary>
        internal LiveTvOwnForm? Own { get; init; }
        internal DirectSource Source { get; init; }
    }

    private sealed record Piece(long Sequence, double Seconds, bool Restarted, byte[] Bytes)
    {
        internal byte[]? Sound { get; init; }
        internal int Run { get; init; }
    }

    internal sealed partial class Session
    {
        private readonly object _gate = new();
        private readonly Channel _channel;
        private readonly Func<double> _now;
        private readonly double _readyAt;
        private readonly List<Piece> _pieces = [];
        private LiveTvTransportStream _encoder;
        private double _nextAt;
        private long _clock = ClockStart;
        private long _next = 1;
        private bool _restarted;
        private double _emptyFrom = double.PositiveInfinity;
        // The newest pieces its playlist names.
        private readonly int _listed;

        internal Session(Channel channel, string? replaces, Func<double> now, bool takesHevc = false)
        {
            (_channel, Replaces, _now) = (channel, replaces, now);
            _encoder = new(channel.Size.Width, channel.Size.Height, channel.Hue) { Captions = channel.Captions?.Invoke() };
            Hangs = channel.Hangs;
            _readyAt = now() + channel.OpensIn;
            _listed = Math.Max(Listed, (int)Math.Ceiling(channel.Rewind / SegmentSeconds));
            // It has been running for as long as it keeps.
            _nextAt = _readyAt - (channel.Held ?? _listed * SegmentSeconds);
            if (takesHevc && channel.Own != null) BeginOwn();
        }

        internal string Id { get; } = Guid.NewGuid().ToString();
        internal string Token { get; } = GrantPrefix + Guid.NewGuid().ToString("N");
        internal string ChannelId => _channel.Id;
        internal string? Replaces { get; }
        internal int Epoch { get; private set; } = 1;
        internal string? EndReason { get; private set; }
        internal bool Reconnecting { get; set; }
        /// <summary>Every read of its stream is taken and never answered.</summary>
        internal volatile bool Hangs;
        internal int MasterReads;
        internal string State => EndReason != null ? "ended" : _now() < _readyAt ? "starting" : Reconnecting ? "reconnecting" : "ready";

        internal void End(string reason) => EndReason ??= reason;

        /// <summary>The source goes away for this long and comes back as a new encoder, on the same playlist.</summary>
        internal void DropOut(double seconds)
        {
            lock (_gate)
            {
                Advance();
                _nextAt += seconds;
                _restarted = true;
            }
        }

        /// <summary>This much of the channel goes by at once, as it does for a viewer who is not looking.</summary>
        internal void GoBy(double seconds)
        {
            lock (_gate)
            {
                Advance();
                _nextAt -= seconds;
            }
        }

        /// <summary>The stream comes in another shape: the playlist is retired, and the master names the next one.</summary>
        internal void ChangeShape(int width, int height)
        {
            lock (_gate)
            {
                Advance();
                Epoch++;
                _pieces.Clear();
                _own = false;
                _encoder = new(width, height, _channel.Hue + 60);
                _clock = ClockStart;
                _next = 1;
                _restarted = false;
                _nextAt = _now() - 4 * SegmentSeconds;
            }
        }

        private void Advance()
        {
            while (_nextAt <= _now() && _nextAt < _emptyFrom)
            {
                if (_own) _pieces.Add(OwnPiece());
                else
                {
                    if (_restarted) _clock = ClockStart;
                    var bytes = _encoder.Segment(_clock, Pictures, _restarted);
                    _pieces.Add(new(_next++, SegmentSeconds, _restarted, bytes));
                    _clock += Pictures * LiveTvTransportStream.PictureTicks;
                }
                _restarted = false;
                _nextAt += SegmentSeconds;
            }
            if (_pieces.Count > _listed + 8) _pieces.RemoveRange(0, _pieces.Count - _listed - 8);
        }

        internal string Playlist()
        {
            lock (_gate)
            {
                Advance();
                var listed = _pieces.TakeLast(_listed).ToArray();
                var gone = _pieces.Take(_pieces.Count - listed.Length).Count(piece => piece.Restarted);
                var text = new StringBuilder("#EXTM3U\n#EXT-X-VERSION:3\n#EXT-X-TARGETDURATION:2\n");
                text.Append(CultureInfo.InvariantCulture, $"#EXT-X-MEDIA-SEQUENCE:{listed[0].Sequence}\n#EXT-X-DISCONTINUITY-SEQUENCE:{gone}\n");
                foreach (var piece in listed)
                {
                    if (piece.Restarted) text.Append("#EXT-X-DISCONTINUITY\n");
                    text.Append(CultureInfo.InvariantCulture, $"#EXTINF:{piece.Seconds:0.000},\nseg_{piece.Sequence:000000}.ts\n");
                }
                return text.ToString();
            }
        }

        internal byte[]? Segment(long sequence)
        {
            lock (_gate) return _pieces.Find(piece => piece.Sequence == sequence)?.Bytes;
        }
    }

    private readonly HttpListener _listener = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly ConcurrentDictionary<string, Session> _sessions = new();
    private int _logoReads;
    private int _withAccount;

    internal LiveTvPlaybackServer(IReadOnlyList<Channel> channels, byte[]? logo = null)
    {
        Channels = channels;
        Logo = logo;
        using var reserve = new TcpListener(IPAddress.Loopback, 0);
        reserve.Start();
        Origin = "http://127.0.0.1:" + ((IPEndPoint)reserve.LocalEndpoint).Port;
        reserve.Stop();
        _listener.Prefixes.Add(Origin + "/");
        _listener.Start();
        _ = Task.Run(AcceptAsync);
    }

    internal string Origin { get; }
    internal IReadOnlyList<Channel> Channels { get; }
    internal byte[]? Logo { get; }
    /// <summary>The image of every channel's on-screen logo.</summary>
    internal byte[]? ScreenArt { get; init; }
    internal ConcurrentQueue<Call> Calls { get; } = new();
    internal volatile Func<Call, Task>? BeforeReply;
    internal volatile bool SingleStream;
    internal volatile bool TvAllowed = true;
    internal volatile int SubtitleOffsetMs;
    internal volatile string? LastChannel;
    /// <summary>How the profile wants its subtitles.</summary>
    internal volatile object? SubtitleLook;
    internal volatile string Revision = "lineup-1";
    internal ConcurrentQueue<Session> Started { get; } = new();
    internal Channel this[string id] => Channels.Single(channel => channel.Id == id);
    /// <summary>How often a stream was asked for with the account's own credential, which it does not need.</summary>
    internal int StreamReadsWithAccount => Volatile.Read(ref _withAccount);
    internal Session Latest => Started.Last();
    internal int Count(string method, string path) => Calls.Count(call => call.Method == method && call.Path == path);

    private async Task AcceptAsync()
    {
        while (_listener.IsListening)
        {
            HttpListenerContext context;
            try { context = await _listener.GetContextAsync(); }
            catch (Exception) when (!_listener.IsListening) { return; }
            catch (HttpListenerException) { continue; }
            _ = Task.Run(() => AnswerAsync(context));
        }
    }

    private async Task AnswerAsync(HttpListenerContext context)
    {
        try
        {
            using var reader = new StreamReader(context.Request.InputStream, Encoding.UTF8);
            var body = await reader.ReadToEndAsync();
            var path = context.Request.Url!.AbsolutePath;
            var call = new Call(context.Request.HttpMethod, path, context.Request.Url.Query, body);
            Calls.Enqueue(call);
            if (path.StartsWith("/api/v2/tv/live/s/", StringComparison.Ordinal)) await StreamAsync(context, path[18..].Split('/'));
            else if (path.StartsWith("/api/v2/tv/channel-logos/", StringComparison.Ordinal)) await LogoAsync(context);
            else if (path.StartsWith("/api/v2/artwork/", StringComparison.Ordinal) && ScreenArt != null) await SendAsync(context, 200, "image/png", ScreenArt);
            else if (path.StartsWith("/api/v2/stream/", StringComparison.Ordinal)) await FilmAsync(context, path[15..]);
            else await JsonAsync(context, call);
        }
        // The player hung up, as it may at any time.
        catch (Exception error) when (error is HttpListenerException or ObjectDisposedException or IOException or OperationCanceledException or InvalidOperationException) { }
    }

    private async Task StreamAsync(HttpListenerContext context, string[] parts)
    {
        if (context.Request.Headers["Authorization"] != null || context.Request.Headers["X-Profile-Id"] != null) Interlocked.Increment(ref _withAccount);
        var session = _sessions.Values.FirstOrDefault(session => session.Token == parts[0]);
        if (session is { Hangs: true }) await Task.Delay(Timeout.Infinite, _stop.Token);
        if (session == null || session.EndReason != null) { await ProblemAsync(context, 410, "tv_session_ended"); return; }
        if (session.State == "starting")
        {
            context.Response.AddHeader("Retry-After", "1");
            await ProblemAsync(context, 503, "dependency_unavailable");
            return;
        }
        // The player came for it: the one it takes the place of is over.
        if (session.Replaces is { } before && _sessions.TryGetValue(before, out var replaced)) replaced.End("replaced");
        if (parts is [_, "stream.ts"])
        {
            await DirectAsync(context, session);
            return;
        }
        if (parts[1] == "master.m3u8")
        {
            Interlocked.Increment(ref session.MasterReads);
            await TextAsync(context, session.IsOwn ? session.OwnMaster() : "#EXTM3U\n#EXT-X-VERSION:3\n#EXT-X-STREAM-INF:BANDWIDTH=4000000,CODECS=\"avc1.42C033,mp4a.40.2\"\ne/" + session.Epoch + "/index.m3u8\n");
            return;
        }
        if (parts[2] != session.Epoch.ToString(CultureInfo.InvariantCulture)) { await ProblemAsync(context, 410, "tv_epoch_retired"); return; }
        if (parts[3] == "index.m3u8") { await TextAsync(context, session.IsOwn ? session.OwnPlaylist("") : session.Playlist()); return; }
        if (parts[3] == "sound.m3u8") { await TextAsync(context, session.OwnPlaylist("sound_")); return; }
        var bytes = session.IsOwn ? session.OwnFile(parts[3]) : session.Segment(long.Parse(parts[3].AsSpan(4, 6), CultureInfo.InvariantCulture));
        if (bytes == null) await ProblemAsync(context, 404, "not_found");
        else await SendAsync(context, 200, "video/mp2t", bytes);
    }

    /// <summary>The logo is still being fetched when it is first asked for.</summary>
    private async Task LogoAsync(HttpListenerContext context)
    {
        if (Logo == null || Interlocked.Increment(ref _logoReads) == 1) await ProblemAsync(context, 503, "dependency_unavailable");
        else await SendAsync(context, 200, "image/png", Logo);
    }

    private async Task JsonAsync(HttpListenerContext context, Call call)
    {
        if (BeforeReply is { } before) await before(call);
        if (AnswerList(call, context.Request.QueryString) is { } list)
        {
            if (list.Problem is { } problem) await ProblemAsync(context, list.Status, problem);
            else await JsonAsync(context, list.Status, list.Body);
            return;
        }
        var parts = call.Path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var query = context.Request.QueryString;
        switch (call.Method, string.Join('/', parts.Skip(2)))
        {
            case ("GET", "tv/capabilities"):
                await JsonAsync(context, 200, new { state = "available", allowed = TvAllowed, supported_modes = Channels.Any(channel => channel.Schedule != null) ? new[] { "scheduled", "live" } : ["live"], timeshift_window_seconds = 1800, live_stall_reports = true, live_hevc = GivesHevc, live_direct = GivesDirect, live_quick_start = HoldsReads, revision = "one" });
                return;
            case ("GET", "playback/capabilities"):
                await JsonAsync(context, 200, new { allowed = true, state = "available", protocol_versions = new[] { 3 }, features = new[] { "fixed_media_file_v1" }, installation_id = Installation });
                return;
            case ("GET", "tv/channels"):
                var limit = int.Parse(query["limit"] ?? "50", CultureInfo.InvariantCulture);
                var at = query["around"] is { } around ? Math.Max(0, Array.FindIndex([.. Channels], channel => channel.Id == around) - limit / 2)
                    : int.Parse(query["offset"] ?? "0", CultureInfo.InvariantCulture);
                await JsonAsync(context, 200, new { items = Channels.Skip(at).Take(limit).Select(Of).ToArray(), position = new { offset = at, total = Channels.Count }, lineup_revision = Revision });
                return;
            case ("GET", "tv/on-now"):
                await JsonAsync(context, 200, OnNow(this[query["channel_id"]!]));
                return;
            case ("PUT", "settings/values/player.subtitle_sync_ms"):
                using (var offset = JsonDocument.Parse(call.Body)) SubtitleOffsetMs = offset.RootElement.GetProperty("value").GetInt32();
                await JsonAsync(context, 200, new { key = "player.subtitle_sync_ms", value = SubtitleOffsetMs, scope = "profile_device" });
                return;
            case ("GET", "settings/values/effective"):
                await JsonAsync(context, 200, new { items = (query.GetValues("keys") ?? []).Select(key => new
                {
                    key,
                    value = key switch
                    {
                        "player.subtitle_sync_ms" => (object)SubtitleOffsetMs,
                        "playback.subtitle_appearance" => SubtitleLook,
                        "playback.max_bitrate_kbps" => MaxBitrateKbps,
                        "tv.last_channel" => LastChannel ?? Channels[0].Id,
                        "tv.timezone" => "Etc/UTC",
                        "tv.on_screen_logos" => true,
                        _ => null,
                    },
                    source = key == "tv.last_channel" ? "profile_device" : "profile",
                }).ToArray() });
                return;
        }
        if (parts is ["api", "v2", "tv", "channels", var id, "tune"] && call.Method == "POST")
        {
            var channel = this[id];
            if (channel.Schedule != null) await JsonAsync(context, 200, TuneOf(channel));
            else await JsonAsync(context, 200, new { status = "session_required", mode = "live", server_time = DateTimeOffset.UtcNow, lineup_revision = Revision, program = ProgramOf(channel, 0) });
        }
        else if (parts is ["api", "v2", "tv", "channels", var start, "session"] && call.Method == "POST")
        {
            var channel = this[start];
            var libraryOpen = Playing > 0;
            if (libraryOpen) Overlapped = true;
            if (SingleStream && (libraryOpen || Started.LastOrDefault() is { EndReason: null })) { await ProblemAsync(context, 409, "tv_stream_limit_reached", "account"); return; }
            if (channel.Refusal is { } refusal) { await ProblemAsync(context, refusal.Status, refusal.Type, refusal.Code); return; }
            using var asked = JsonDocument.Parse(call.Body);
            var capabilities = asked.RootElement.GetProperty("client_capabilities");
            var direct = capabilities.TryGetProperty("direct", out _);
            var hevc = capabilities.TryGetProperty("video_codecs", out _);
            // As a server that does not know them does.
            if (direct && !GivesDirect || hevc && !GivesHevc || capabilities.TryGetProperty("quick_start", out _) ||
                !GivesHevc && !GivesDirect && capabilities.EnumerateObject().Any())
            {
                await ProblemAsync(context, 422, "validation_failed");
                return;
            }
            var session = new Session(channel, asked.RootElement.TryGetProperty("replace_session_id", out var replaces) ? replaces.GetString() : null, () => _clock.Elapsed.TotalSeconds, hevc)
            {
                Direct = direct && channel.Source != DirectSource.None && !capabilities.TryGetProperty("max_bitrate", out _),
            };
            _sessions[session.Id] = session;
            Started.Enqueue(session);
            await JsonAsync(context, 201, Of(session));
        }
        else if (parts is ["api", "v2", "tv", "sessions", var name, ..] && _sessions.TryGetValue(name, out var held))
        {
            if (!GivesDirect && query["release"] != null || !HoldsReads && query["wait_seconds"] != null)
            {
                await ProblemAsync(context, 422, "validation_failed");
                return;
            }
            if (call.Method == "GET" && query["wait_seconds"] == "10")
                await held.WaitForReadyAsync(_stop.Token);
            if (call.Method == "DELETE")
            {
                held.End("stopped");
                await SendAsync(context, 204, null, []);
            }
            else if (parts.Length == 6 && held.EndReason != null) await ProblemAsync(context, 410, "tv_session_ended");
            else await JsonAsync(context, 200, Of(held));
        }
        else if (parts is ["api", "v2", "tv", "favorites", var star])
        {
            this[star].Favorite = call.Method == "PUT";
            await SendAsync(context, 204, null, []);
        }
        else if (call is { Method: "PUT", Path: "/api/v2/settings/values/tv.last_channel" })
        {
            using var write = JsonDocument.Parse(call.Body);
            LastChannel = write.RootElement.GetProperty("value").GetString();
            await JsonAsync(context, 200, new { key = "tv.last_channel", value = LastChannel, scope = "profile_device" });
        }
        else if (!await LibraryAsync(context, call, parts)) await ProblemAsync(context, 404, "not_found");
    }

    private object Of(Session session) => new
    {
        id = session.Id,
        channel_id = session.ChannelId,
        state = session.State,
        delivery = session.Direct && session.EndReason == null ? "direct" : null,
        stream_url = session.Direct && session.EndReason == null ? $"/api/v2/tv/live/s/{session.Token}/stream.ts" : null,
        master_url = session.Direct ? "" : session.EndReason == null ? $"/api/v2/tv/live/s/{session.Token}/master.m3u8" : null,
        heartbeat_interval_seconds = session.Direct ? 15 : 1,
        timeshift_window_seconds = this[session.ChannelId].Rewind,
        inventory = new { captions = session.Direct ? [] : this[session.ChannelId].CaptionServices },
        end_reason = session.EndReason,
        playback = this[session.ChannelId].Playback ?? (this[session.ChannelId].Own != null ? new { video = new { codec = session.IsOwn ? "hevc" : "h264" } } : null),
    };

    private object Of(Channel channel) => new
    {
        id = channel.Id, name = channel.Name, number = channel.Number, mode = channel.Schedule == null ? "live" : "scheduled", color = channel.Color, favorite = channel.Favorite, listed = true,
        group = channel.Group, unplayable = channel.Unplayable,
        on_screen_logo = channel.ScreenLogo, on_screen_logo_url = channel.ScreenLogo == null ? null : "/api/v2/artwork/screen-logo.png?sig=" + Guid.NewGuid().ToString("N"),
        logo_url = Logo != null && (channel.HasLogo || channel == Channels[0]) ? "/api/v2/tv/channel-logos/one.png?sig=" + Guid.NewGuid().ToString("N") : null,
    };

    private static object? ProgramOf(Channel channel, int later)
    {
        if (channel.Schedule != null) return Scheduled(channel, later);
        if (channel.Program == null) return null;
        var now = DateTimeOffset.UtcNow;
        var from = new DateTimeOffset(now.Year, now.Month, now.Day, now.Hour, 0, 0, TimeSpan.Zero).AddHours(later);
        return new
        {
            id = $"{channel.Id}-{from.ToUnixTimeSeconds()}", channel_id = channel.Id, start_at = from, end_at = from.AddHours(1),
            title = later == 0 ? channel.Program : "The Late Bulletin", subtitle = later == 0 ? "The Long Tide" : null,
            season_number = later == 0 ? 2 : (int?)null, episode_number = later == 0 ? 6 : (int?)null, is_live = false, is_new = later == 0, listing = "guide",
        };
    }

    private object OnNow(Channel channel) => new
    {
        items = new[]
        {
            new
            {
                channel = Of(channel),
                now = ProgramOf(channel, 0) is { } now ? new { program = now } : null,
                upcoming = ProgramOf(channel, 1) is { } next ? new[] { new { program = next } } : [],
            },
        },
        server_time = DateTimeOffset.UtcNow,
        lineup_revision = Revision,
    };

    private static Task JsonAsync(HttpListenerContext context, int status, object? value)
        => SendAsync(context, status, "application/json", JsonSerializer.SerializeToUtf8Bytes(value));

    private static Task ProblemAsync(HttpListenerContext context, int status, string type, string? code = null)
        => SendAsync(context, status, "application/problem+json", JsonSerializer.SerializeToUtf8Bytes(new
        {
            type = "https://siloserver.org/docs/api/v2/problems/" + type, title = type, status, detail = "For the log.",
            errors = code == null ? [] : new[] { new { code, location = "body", detail = "For the log." } },
        }));

    private static Task TextAsync(HttpListenerContext context, string text)
        => SendAsync(context, 200, "application/vnd.apple.mpegurl", Encoding.UTF8.GetBytes(text));

    private static async Task SendAsync(HttpListenerContext context, int status, string? type, byte[] body)
    {
        context.Response.StatusCode = status;
        if (type != null) context.Response.ContentType = type;
        if (status != 204) context.Response.ContentLength64 = body.Length;
        if (body.Length > 0) await context.Response.OutputStream.WriteAsync(body);
        context.Response.Close();
    }

    public void Dispose()
    {
        _stop.Cancel();
        _listener.Close();
    }
}
