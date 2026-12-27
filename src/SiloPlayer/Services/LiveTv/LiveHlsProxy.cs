using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.LiveTv;

namespace SiloPlayer.Services.LiveTv;

public enum LiveRelayEvent
{
    /// <summary>The upstream playlist was read and has something new; <see cref="LiveHlsProxy.Window"/> is up to date.</summary>
    Advanced,
    /// <summary>The stream changed its shape: the session is fine, and its master is to be loaded again.</summary>
    EpochRetired,
    /// <summary>The session is over, or this address is no longer good for it: the session is to be read for the reason.</summary>
    SessionGone,
}

/// <summary>What the player of a channel needs of the relay of one load.</summary>
public interface ILiveRelay
{
    /// <summary>What the channel holds now, on the timeline mpv plays; null before the first playlist.</summary>
    LiveWindow? Window { get; }
    /// <summary>Raised on a worker thread.</summary>
    event Action<ILiveRelay, LiveRelayEvent>? Raised;
    /// <summary>Starts reading the channel, and answers the address to give to mpv.</summary>
    string Start();
    /// <summary>Stops at once and closes every request mpv has open.</summary>
    void Stop();
}

/// <summary>The relay's own waits, short in tests.</summary>
internal sealed record LiveRelayTimings
{
    public TimeSpan RetryFirst { get; init; } = TimeSpan.FromMilliseconds(500);
    public TimeSpan RetryMost { get; init; } = TimeSpan.FromSeconds(2);
    /// <summary>The longest wait an answer may ask for.</summary>
    public TimeSpan RetryAfterMost { get; init; } = TimeSpan.FromSeconds(30);
    /// <summary>A segment that brings nothing for this long is given up; the player goes on after it.</summary>
    public TimeSpan SegmentGiveUp { get; init; } = TimeSpan.FromSeconds(20);
    /// <summary>How long one answer of the playlist may take.</summary>
    public TimeSpan PlaylistDeadline { get; init; } = TimeSpan.FromSeconds(10);
    /// <summary>How long the player waits for the first playlist, inside its own network timeout.</summary>
    public TimeSpan FirstPlaylist { get; init; } = TimeSpan.FromSeconds(25);
    /// <summary>The upstream playlist is read again after its target duration times this.</summary>
    public double Pace { get; init; } = 1;
}

/// <summary>
/// The loopback relay one load of a live channel plays through. mpv is given one media playlist here
/// and never sees the upstream address, which is the session's grant.
/// <list type="bullet">
/// <item>A pump reads the upstream playlist by itself, whether or not mpv asks. So the live edge, a
/// retired epoch and the end of the session are known while mpv is paused or reading far behind, and
/// the reads keep the session alive.</item>
/// <item>"Ask again" answers and lost connections are retried here: FFmpeg would end the file for a
/// playlist and skip a segment. mpv only sees a slow answer.</item>
/// <item>The segments pass through <see cref="LiveTsRetimer"/>, so mpv has one timeline across the
/// dropouts of the source.</item>
/// </list>
/// Events are raised on a worker thread, and none after <see cref="Stop"/> has returned to a caller
/// that then ignores this relay's <see cref="Load"/>.
/// </summary>
public sealed class LiveHlsProxy : ILiveRelay, IDisposable
{
    private const int CopyBufferSize = 64 * 1024;
    private const int MaxPlaylistBytes = 4 * 1024 * 1024;
    private const int MaxProblemBytes = 64 * 1024;
    // The server allows six at once.
    private const int MaxSegmentReads = 4;
    // This many copies in a row that are behind the one before: the playlist started over.
    private const int MaxBehind = 5;
    private const int KeptAddresses = 64;

    private sealed record Copy(int Number, byte[] Body);
    private sealed class RelayOver(LiveRelayEvent reason) : Exception
    {
        public LiveRelayEvent Reason { get; } = reason;
    }

    private readonly Uri _master;
    private readonly Uri? _serverOrigin;
    private readonly HttpClient _http;
    private readonly LiveRelayTimings _timings;
    private readonly string _routeToken = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
    private readonly LiveTimelineMap _map = new();
    private readonly SemaphoreSlim _segmentReads = new(MaxSegmentReads, MaxSegmentReads);
    private readonly ConcurrentDictionary<int, Task> _clients = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly object _gate = new();
    private readonly SortedDictionary<long, Uri> _addresses = [];
    private TaskCompletionSource _newer = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Copy? _copy;
    private int _servedCopy;
    private long _servedAt;
    private double _target = 2;
    private bool _over;
    private TcpListener? _listener;
    private Task _accepting = Task.CompletedTask;
    private Task _pumping = Task.CompletedTask;
    private int _nextClient;
    private int _stopped;

    /// <param name="master">The session's master playlist, absolute. It is a bearer address.</param>
    /// <param name="load">Numbers this load: requests and events of an earlier one belong to nobody.</param>
    /// <param name="serverOrigin">The connected server, not necessarily the host of the master playlist.</param>
    public LiveHlsProxy(Uri master, long load, Uri? serverOrigin = null)
        : this(master, load, PlaybackDeliveryHttp.CreateHandler(), new(), serverOrigin) { }

    internal LiveHlsProxy(Uri master, long load, HttpMessageHandler handler, LiveRelayTimings timings, Uri? serverOrigin = null)
    {
        if (!PlaybackDeliveryUrl.IsHttpUrl(master)) throw new ArgumentException("The live stream must have an absolute HTTP or HTTPS address.");
        _master = master;
        _serverOrigin = serverOrigin;
        Load = load;
        _timings = timings;
        _http = new(handler) { Timeout = Timeout.InfiniteTimeSpan };
    }

    public long Load { get; }

    /// <summary>What the channel holds now, on the timeline mpv plays; null before the first playlist.</summary>
    public LiveWindow? Window => _map.Window;

    /// <summary>At most one of the two endings is raised, once.</summary>
    public event Action<ILiveRelay, LiveRelayEvent>? Raised;

    /// <summary>Starts reading the channel, and answers the address to give to mpv.</summary>
    public string Start()
    {
        ObjectDisposedException.ThrowIf(_stopped != 0, this);
        if (_listener != null) throw new InvalidOperationException("The live relay has already been started.");
        var listener = new TcpListener(IPAddress.Loopback, 0);
        try { listener.Start(); }
        catch
        {
            listener.Dispose();
            throw;
        }
        _listener = listener;
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        _accepting = Task.Run(() => AcceptAsync(listener, _stop.Token));
        _pumping = Task.Run(() => PumpAsync(_stop.Token));
        Log($"load {Load} started");
        return $"http://127.0.0.1:{port}/live/{Load}/index.m3u8?k={_routeToken}";
    }

    /// <summary>
    /// Stops at once: every request mpv has open is closed, so nothing in mpv waits for an upstream
    /// that hangs. Safe to call twice and from any thread.
    /// </summary>
    public void Stop()
    {
        if (Interlocked.Exchange(ref _stopped, 1) != 0) return;
        // The flag is up at once; what waits on it goes on elsewhere, not on the caller's thread.
        _ = _stop.CancelAsync();
        try { _listener?.Dispose(); } catch (SocketException) { }
        _ = CleanUpAsync();
    }

    public void Dispose() => Stop();

    /// <summary>Everything the relay had running is over. For tests.</summary>
    internal Task Stopped => Task.WhenAll(_clients.Values.Append(_accepting).Append(_pumping));

    private async Task CleanUpAsync()
    {
        try { await Stopped.ConfigureAwait(false); }
        catch (Exception error) { Log($"load {Load} stop: {error.GetType().Name}"); }
        _http.Dispose();
        Log($"load {Load} stopped");
    }

    // --- upstream: the playlist

    private async Task PumpAsync(CancellationToken ct)
    {
        try
        {
            // One variant, whose address carries what it needs in its query. It stays the same for the epoch.
            var (master, masterAddress) = await ReadPlaylistAsync(_master, isMaster: true, static text => LivePlaylistParser.ParseMaster(text), ct).ConfigureAwait(false);
            var address = Resolve(masterAddress, master) ?? throw new RelayOver(LiveRelayEvent.SessionGone);
            var behind = 0;
            while (true)
            {
                var (playlist, from) = await ReadPlaylistAsync(address, isMaster: false, LivePlaylistParser.ParseMedia, ct).ConfigureAwait(false);
                var change = _map.Apply(playlist);
                behind = change == LiveTimelineChange.Behind ? behind + 1 : 0;
                // A playlist that starts over under the same address: the master names what is current.
                if (behind >= MaxBehind) throw new RelayOver(LiveRelayEvent.EpochRetired);
                if (change == LiveTimelineChange.Grown)
                {
                    Publish(playlist, from);
                    Raise(LiveRelayEvent.Advanced);
                }
                // Half of the wait when nothing new came, as a player of the playlist would (RFC 8216, 6.3.4).
                var wait = playlist.TargetDuration * _timings.Pace * (change == LiveTimelineChange.Grown ? 1 : 0.5);
                await Task.Delay(TimeSpan.FromSeconds(Math.Clamp(wait, 0.01, 60)), ct).ConfigureAwait(false);
            }
        }
        catch (RelayOver over) { End(over.Reason); }
        catch (Exception) when (ct.IsCancellationRequested) { }
        catch (Exception error)
        {
            Log($"load {Load} pump: {error.GetType().Name} {LocalLog.RedactDiagnosticText(error.Message)}");
            End(LiveRelayEvent.SessionGone);
        }
    }

    /// <summary>Reads a playlist for as long as that takes: only an answer that it is over ends the wait.</summary>
    private async Task<(T Playlist, Uri From)> ReadPlaylistAsync<T>(Uri address, bool isMaster, Func<string, T> parse, CancellationToken ct)
    {
        for (var failures = 0; ; failures++)
        {
            TimeSpan? asked = null;
            string trouble;
            using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                deadline.CancelAfter(_timings.PlaylistDeadline);
                try
                {
                    using var response = await SendAsync(address, deadline.Token).ConfigureAwait(false);
                    if (response.IsSuccessStatusCode)
                    {
                        await response.Content.LoadIntoBufferAsync(MaxPlaylistBytes, deadline.Token).ConfigureAwait(false);
                        var text = await response.Content.ReadAsStringAsync(deadline.Token).ConfigureAwait(false);
                        return (parse(text), response.RequestMessage!.RequestUri!);
                    }
                    await ThrowIfOverAsync(response, isMaster, deadline.Token).ConfigureAwait(false);
                    asked = RetryAfter(response);
                    trouble = $"HTTP {(int)response.StatusCode}";
                }
                catch (Exception error) when (error is HttpRequestException or IOException or FormatException or OperationCanceledException && !ct.IsCancellationRequested)
                {
                    trouble = error.GetType().Name;
                }
            }
            if (failures == 0) Log($"load {Load} {(isMaster ? "master" : "playlist")} waits: {trouble}");
            await Task.Delay(asked ?? Backoff(failures), ct).ConfigureAwait(false);
        }
    }

    /// <summary>Which answers mean that this address will not play any more, and what is to be done then.</summary>
    private static async Task ThrowIfOverAsync(HttpResponseMessage response, bool isMaster, CancellationToken ct)
    {
        var status = (int)response.StatusCode;
        if (status is 408 or 429 or (>= 500 and not 501)) return;
        // Two answers are 410. The epoch's leaves the session as it is; for anything else, and for one that
        // cannot be read, the session is asked.
        var retired = !isMaster && status == 410 && await ProblemTypeAsync(response, ct).ConfigureAwait(false) == "tv_epoch_retired";
        throw new RelayOver(retired ? LiveRelayEvent.EpochRetired : LiveRelayEvent.SessionGone);
    }

    private static async Task<string?> ProblemTypeAsync(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            await response.Content.LoadIntoBufferAsync(MaxProblemBytes, ct).ConfigureAwait(false);
            using var body = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false));
            if (body.RootElement.ValueKind != JsonValueKind.Object || !body.RootElement.TryGetProperty("type", out var type) || type.ValueKind != JsonValueKind.String) return null;
            var path = type.GetString()!.Split('?', '#')[0];
            return path[(path.LastIndexOf('/') + 1)..];
        }
        catch (Exception error) when (error is JsonException or HttpRequestException or IOException or InvalidOperationException) { return null; }
    }

    /// <summary>The path is the authorization: no account credential goes with it, and nothing is added to the address.</summary>
    private Task<HttpResponseMessage> SendAsync(Uri address, CancellationToken ct)
        => PlaybackDeliveryHttp.SendAsync(_http, address,
            destination => PlaybackDeliveryHttp.CreateRequest(HttpMethod.Get, destination, _serverOrigin), ct);

    private static Uri? Resolve(Uri from, string address)
        => Uri.TryCreate(from, address, out var resolved) && PlaybackDeliveryUrl.IsHttpUrl(resolved) ? resolved : null;

    private TimeSpan Backoff(int failures)
        => TimeSpan.FromMilliseconds(Math.Min(_timings.RetryFirst.TotalMilliseconds * Math.Pow(2, Math.Min(failures, 10)), _timings.RetryMost.TotalMilliseconds));

    private TimeSpan? RetryAfter(HttpResponseMessage response)
    {
        var asked = response.Headers.RetryAfter?.Delta;
        if (asked == null && response.Headers.RetryAfter?.Date is { } date) asked = date - DateTimeOffset.UtcNow;
        if (asked is not { } wait || wait <= TimeSpan.Zero) return null;
        return wait < _timings.RetryAfterMost ? wait : _timings.RetryAfterMost;
    }

    private void Publish(LivePlaylistDocument playlist, Uri from)
    {
        // The playlist as mpv gets it: local addresses, one run. The discontinuities are gone with the
        // timestamps that made them.
        var text = new StringBuilder("#EXTM3U\n#EXT-X-VERSION:3\n");
        text.Append(CultureInfo.InvariantCulture, $"#EXT-X-TARGETDURATION:{(long)Math.Ceiling(playlist.TargetDuration)}\n");
        text.Append(CultureInfo.InvariantCulture, $"#EXT-X-MEDIA-SEQUENCE:{playlist.MediaSequence}\n");
        if (playlist.HoldBack is { } holdBack) text.Append(CultureInfo.InvariantCulture, $"#EXT-X-START:TIME-OFFSET=-{holdBack:0.###}\n");
        foreach (var segment in playlist.Segments)
            text.Append(CultureInfo.InvariantCulture, $"#EXTINF:{segment.Duration:0.000###},\nseg/{segment.Sequence}.ts?k={_routeToken}\n");
        TaskCompletionSource waiting;
        lock (_gate)
        {
            foreach (var segment in playlist.Segments)
                if (Resolve(from, segment.Uri) is { } address) _addresses[segment.Sequence] = address;
            while (_addresses.Count > 0 && _addresses.Keys.First() is var oldest && oldest < playlist.MediaSequence - KeptAddresses) _addresses.Remove(oldest);
            _target = playlist.TargetDuration;
            _copy = new((_copy?.Number ?? 0) + 1, Encoding.ASCII.GetBytes(text.ToString()));
            waiting = _newer;
            _newer = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        waiting.TrySetResult();
    }

    /// <summary>
    /// The stream is over for this relay. mpv keeps getting the last playlist and may play what it has
    /// until the owner of the relay has acted.
    /// </summary>
    private void End(LiveRelayEvent reason)
    {
        TaskCompletionSource waiting;
        lock (_gate)
        {
            if (_over) return;
            _over = true;
            waiting = _newer;
        }
        waiting.TrySetResult();
        Log($"load {Load} over: {reason}");
        Raise(reason);
    }

    private void Raise(LiveRelayEvent what)
    {
        if (_stop.IsCancellationRequested) return;
        try { Raised?.Invoke(this, what); }
        catch (Exception error) { Log($"load {Load} listener: {error.GetType().Name}"); }
    }

    // --- downstream: mpv

    private async Task AcceptAsync(TcpListener listener, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var client = await listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
                if (_clients.Count >= LoopbackPlaybackRequest.MaxActiveClients)
                {
                    client.Dispose();
                    continue;
                }
                var id = Interlocked.Increment(ref _nextClient);
                var serving = ServeAsync(client, ct);
                _clients[id] = serving;
                _ = serving.ContinueWith(_ => _clients.TryRemove(id, out var _), CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }
            catch (Exception) when (ct.IsCancellationRequested) { return; }
            catch (ObjectDisposedException) { return; }
            catch (SocketException error)
            {
                Log($"load {Load} accept: {error.SocketErrorCode}");
                try { await Task.Delay(100, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { return; }
            }
        }
    }

    private async Task ServeAsync(TcpClient client, CancellationToken ct)
    {
        using (client)
        {
            try
            {
                client.NoDelay = true;
                var stream = client.GetStream();
                var request = await LoopbackPlaybackRequest.ReadAsync(stream, ct).ConfigureAwait(false);
                if (request == null)
                {
                    await HeaderAsync(stream, 400, "Bad Request", null, 0, ct).ConfigureAwait(false);
                    return;
                }
                var headOnly = request.Method.Equals("HEAD", StringComparison.OrdinalIgnoreCase);
                if (!headOnly && !request.Method.Equals("GET", StringComparison.OrdinalIgnoreCase))
                {
                    await HeaderAsync(stream, 405, "Method Not Allowed", null, 0, ct).ConfigureAwait(false);
                    return;
                }
                switch (Route(request.Target))
                {
                    case "index.m3u8":
                        await ServePlaylistAsync(stream, headOnly, ct).ConfigureAwait(false);
                        return;
                    case { } name when name.StartsWith("seg/", StringComparison.Ordinal) && name.EndsWith(".ts", StringComparison.Ordinal)
                        && long.TryParse(name.AsSpan(4, name.Length - 7), NumberStyles.None, CultureInfo.InvariantCulture, out var sequence):
                        // FFmpeg asks for a whole segment, as "from byte 0" at most.
                        if (request.Headers.TryGetValue("Range", out var range) && range is not ("bytes=0-" or ""))
                            await HeaderAsync(stream, 416, "Range Not Satisfiable", null, 0, ct).ConfigureAwait(false);
                        else await ServeSegmentAsync(client.Client, stream, sequence, headOnly, ct).ConfigureAwait(false);
                        return;
                    default:
                        await HeaderAsync(stream, 404, "Not Found", null, 0, ct).ConfigureAwait(false);
                        return;
                }
            }
            catch (OperationCanceledException) { }
            // mpv hung up, as it does on every seek and stop.
            catch (IOException) { }
            catch (SocketException) { }
            catch (Exception error) { Log($"load {Load} client: {error.GetType().Name} {LocalLog.RedactDiagnosticText(error.Message)}"); }
        }
    }

    /// <summary>What of this load is asked for; null for another load, another relay or a stranger.</summary>
    private string? Route(string target)
    {
        var parts = target.Split('?', 2);
        var own = $"/live/{Load}/";
        return parts.Length == 2 && parts[1] == "k=" + _routeToken && parts[0].StartsWith(own, StringComparison.Ordinal) ? parts[0][own.Length..] : null;
    }

    private async Task ServePlaylistAsync(NetworkStream stream, bool headOnly, CancellationToken ct)
    {
        Copy? copy;
        using (var patience = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            var first = true;
            while (true)
            {
                Task newer;
                TimeSpan longest;
                lock (_gate)
                {
                    copy = _copy;
                    // The newest one, or the wait for a newer than mpv has had: at most a target duration.
                    // Asked out of its turn, as after a seek, mpv wants what there is.
                    if (_over || (copy != null && (copy.Number > _servedCopy
                        || Stopwatch.GetElapsedTime(_servedAt).TotalSeconds < _target * _timings.Pace * 0.4))) break;
                    newer = _newer.Task;
                    longest = copy == null ? _timings.FirstPlaylist : TimeSpan.FromSeconds(_target * _timings.Pace);
                }
                if (first) patience.CancelAfter(longest);
                first = false;
                try { await newer.WaitAsync(patience.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested) { break; }
            }
            if (copy != null && !headOnly)
                lock (_gate)
                {
                    _servedCopy = Math.Max(_servedCopy, copy.Number);
                    _servedAt = Stopwatch.GetTimestamp();
                }
        }
        if (copy == null)
        {
            await HeaderAsync(stream, 503, "Service Unavailable", null, 0, ct).ConfigureAwait(false);
            return;
        }
        await HeaderAsync(stream, 200, "OK", "application/vnd.apple.mpegurl", copy.Body.Length, ct).ConfigureAwait(false);
        if (!headOnly) await stream.WriteAsync(copy.Body, ct).ConfigureAwait(false);
    }

    private async Task ServeSegmentAsync(Socket client, NetworkStream stream, long sequence, bool headOnly, CancellationToken ct)
    {
        Uri? address;
        lock (_gate) _addresses.TryGetValue(sequence, out address);
        if (address == null)
        {
            // It has left the playlist: FFmpeg goes on with the next.
            await HeaderAsync(stream, 404, "Not Found", null, 0, ct).ConfigureAwait(false);
            return;
        }
        await _segmentReads.WaitAsync(ct).ConfigureAwait(false);
        try { await CopySegmentAsync(client, stream, sequence, address, headOnly, ct).ConfigureAwait(false); }
        finally { _segmentReads.Release(); }
    }

    /// <summary>
    /// Passes one segment on. A read that breaks off is made again and goes on where it broke: a
    /// segment never changes, so what went out already is skipped.
    /// </summary>
    private async Task CopySegmentAsync(Socket client, NetworkStream stream, long sequence, Uri address, bool headOnly, CancellationToken ct)
    {
        LiveTsRetimer? retimer = null;
        var moved = new ArrayBufferWriter<byte>(CopyBufferSize + 1024);
        var buffer = ArrayPool<byte>.Shared.Rent(CopyBufferSize);
        using var patience = CancellationTokenSource.CreateLinkedTokenSource(ct);
        patience.CancelAfter(_timings.SegmentGiveUp);
        long consumed = 0;
        long? length = null;
        var started = false;
        async Task ForwardAsync()
        {
            if (moved.WrittenCount == 0) return;
            await stream.WriteAsync(moved.WrittenMemory, ct).ConfigureAwait(false);
            moved.ResetWrittenCount();
        }
        try
        {
            for (var failures = 0; ; failures++)
            {
                if (failures > 0 && HasHungUp(client)) return;
                TimeSpan? asked = null;
                try
                {
                    using var response = await SendAsync(address, patience.Token).ConfigureAwait(false);
                    if (response.StatusCode == HttpStatusCode.NotFound)
                    {
                        if (!started) await HeaderAsync(stream, 404, "Not Found", null, 0, ct).ConfigureAwait(false);
                        return;
                    }
                    if (response.IsSuccessStatusCode)
                    {
                        var total = response.Content.Headers.ContentLength;
                        // Another file than the one that broke off cannot be joined to it.
                        if (started && total != length) return;
                        if (!started)
                        {
                            length = total;
                            started = true;
                            await HeaderAsync(stream, 200, "OK", "video/mp2t", length, ct).ConfigureAwait(false);
                            if (headOnly) return;
                            retimer = new(_map.OffsetOf(sequence), picture => _map.Learn(sequence, picture));
                        }
                        await using var body = await response.Content.ReadAsStreamAsync(patience.Token).ConfigureAwait(false);
                        var skip = consumed;
                        while (true)
                        {
                            int read;
                            try { read = await body.ReadAsync(buffer.AsMemory(0, CopyBufferSize), patience.Token).ConfigureAwait(false); }
                            // Told apart from mpv hanging up below, which ends the copy.
                            catch (IOException error) { throw new HttpRequestException("The segment broke off.", error); }
                            if (read == 0) break;
                            var again = (int)Math.Min(skip, read);
                            skip -= again;
                            if (again < read)
                            {
                                consumed += read - again;
                                retimer!.Write(buffer.AsSpan(again, read - again), moved);
                                // The time mpv takes to take it is not the server's: paused with full buffers, it takes nothing for minutes.
                                patience.CancelAfter(Timeout.InfiniteTimeSpan);
                                await ForwardAsync().ConfigureAwait(false);
                                // Re-reading a discarded prefix is not progress.
                                patience.CancelAfter(_timings.SegmentGiveUp);
                            }
                        }
                        if (length is { } whole && consumed < whole) throw new HttpRequestException("The segment broke off.");
                        retimer!.Complete(moved);
                        await ForwardAsync().ConfigureAwait(false);
                        if (retimer.Failed)
                        {
                            Log($"load {Load} segment {sequence} kept its own times");
                            _map.MarkUnreliable();
                        }
                        return;
                    }
                    await ThrowIfOverAsync(response, isMaster: false, patience.Token).ConfigureAwait(false);
                    asked = RetryAfter(response);
                }
                catch (HttpRequestException) { }
                await Task.Delay(asked ?? Backoff(failures), patience.Token).ConfigureAwait(false);
            }
        }
        catch (RelayOver over)
        {
            End(over.Reason);
            if (!started) await HeaderAsync(stream, 404, "Not Found", null, 0, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            Log($"load {Load} segment {sequence} given up");
            // One that has begun is closed short, which FFmpeg takes as its end.
            if (!started) await HeaderAsync(stream, 504, "Gateway Timeout", null, 0, ct).ConfigureAwait(false);
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    private static bool HasHungUp(Socket client)
    {
        try { return client.Poll(0, SelectMode.SelectRead) && client.Available == 0; }
        catch (Exception error) when (error is SocketException or ObjectDisposedException) { return true; }
    }

    private static Task HeaderAsync(NetworkStream stream, int status, string reason, string? type, long? length, CancellationToken ct)
    {
        var header = new StringBuilder();
        header.Append(CultureInfo.InvariantCulture, $"HTTP/1.1 {status} {reason}\r\n");
        if (type != null) header.Append(CultureInfo.InvariantCulture, $"Content-Type: {type}\r\n");
        if (length is { } bytes) header.Append(CultureInfo.InvariantCulture, $"Content-Length: {bytes}\r\n");
        header.Append("Cache-Control: no-store\r\nConnection: close\r\n\r\n");
        return stream.WriteAsync(Encoding.ASCII.GetBytes(header.ToString()), ct).AsTask();
    }

    // Never an address: only what happened, by load and segment number.
    private static void Log(string message) => LocalLog.AppendLine("live_relay.txt", message);
}
