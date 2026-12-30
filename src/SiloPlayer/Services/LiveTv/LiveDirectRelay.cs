using System.Buffers;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.LiveTv;
using static SiloPlayer.Services.LiveTv.LiveHlsProxy;
using static SiloPlayer.Core.Services.LiveTv.LiveTsRetimer;

namespace SiloPlayer.Services.LiveTv;

public interface ILiveDirectRelay : ILiveRelay
{
    Task<string> StartAsync() => Task.FromResult(Start());
    bool HasCaptions { get; }
    void SetWindow(double seconds);
    /// <summary>A new local file at the requested media time. Null asks the server for live again.</summary>
    string PlayAt(double? seconds);
    Task Stopped { get; }
}

/// <summary>
/// A direct session has exactly one reader at the server, even during a pause or a seek. mpv reads a
/// plain local TS immediately. A seek opens another local file beginning at a saved random access
/// picture and then reads right through into the arriving bytes. No playlist or segment wait at tune-in.
/// </summary>
internal sealed class LiveDirectRelay : ILiveDirectRelay, IDisposable
{
    private const int Block = 64 * 1024;
    // Only unsent bytes are queued, even with rewind switched off. A slow player cannot stop ingest.
    private const int InFlight = 4 * 1024 * 1024;
    private sealed record Batch(long Offset, byte[] Data, double End, long Run);
    private sealed class Input(string path, double? seconds)
    {
        public string Path { get; } = path;
        public double? Seconds { get; } = seconds;
        public CancellationTokenSource Replaced { get; } = new();
        public int Opened;
    }

    private readonly Uri _stream;
    private readonly Uri? _origin;
    private readonly HttpClient _http;
    private readonly Func<string> _directory;
    private readonly TimeProvider _time;
    private readonly long _load;
    private readonly CancellationTokenSource _stop = new();
    private readonly TaskCompletionSource _first = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly ConcurrentDictionary<int, Task> _clients = new();
    private TcpListener? _listener;
    private int _port;
    private Task _binding = Task.CompletedTask;
    private Task _previous = Task.CompletedTask, _accepting = Task.CompletedTask, _pumping = Task.CompletedTask;
    private Input? _input;
    private int _stopping;

    // Workers only. No UI property, seek, pause or stop takes the lock that protects disk access.
    private readonly object _data = new();
    private readonly Queue<Batch> _sending = [];
    private TaskCompletionSource _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private CancellationTokenSource? _reading;
    private LiveDirectRewind? _rewind;
    private long _next;
    private long _ticks = (long)(LiveTimelineMap.FirstStart * TicksPerSecond);
    private double _seconds, _holdBack, _announced;
    private volatile LiveWindow? _window;
    private volatile bool _captions;
    private readonly object _delivered = new();
    private LivePictureDelivery _delivery;
    private long _pictures;
    private double _sent;

    public LiveDirectRelay(Uri stream, long load, double seconds, Func<string> directory, Uri? origin = null,
        HttpMessageHandler? handler = null, TimeProvider? time = null)
    {
        if (!PlaybackDeliveryUrl.IsHttpUrl(stream)) throw new ArgumentException("A live stream needs an HTTP or HTTPS address.");
        _stream = stream;
        _origin = origin;
        _load = load;
        _seconds = seconds;
        _directory = directory;
        _time = time ?? TimeProvider.System;
        _http = new(handler ?? PlaybackDeliveryHttp.CreateHandler()) { Timeout = Timeout.InfiniteTimeSpan };
    }

    public event Action<ILiveRelay, LiveRelayEvent>? Raised;
    public Task Stopped => _stopped.Task;
    public bool HasCaptions => _captions;
    public LiveWindow? Window => _window;
    public long PicturesSent => Interlocked.Read(ref _pictures);
    public LivePictureDelivery PictureDelivery { get { lock (_delivered) return _delivery; } }
    public double PictureSecondsSent => PictureDelivery.Seconds;

    public void ContinueFrom(ILiveRelay previous)
    {
        if (previous is ILiveDirectRelay direct) _previous = direct.Stopped;
    }

    public Task<string> StartAsync()
    {
        var start = Task.Run(Start);
        _binding = start;
        return start;
    }

    public string Start()
    {
        ObjectDisposedException.ThrowIf(_stopping != 0, this);
        if (_listener != null) throw new InvalidOperationException("The live relay has already started.");
        var listener = new TcpListener(IPAddress.Loopback, 0);
        try { listener.Start(); }
        catch { listener.Dispose(); Stop(); throw; }
        _listener = listener;
        _port = ((IPEndPoint)listener.LocalEndpoint).Port;
        _accepting = Task.Run(() => AcceptAsync(listener, _stop.Token));
        _pumping = Task.Run(() => PumpAsync(_stop.Token));
        return PlayAt(null);
    }

    public string PlayAt(double? seconds)
    {
        var input = new Input($"/live/{_load}/stream.ts?k={Convert.ToHexString(RandomNumberGenerator.GetBytes(16))}", seconds);
        var previous = Interlocked.Exchange(ref _input, input);
        if (previous != null) _ = previous.Replaced.CancelAsync();
        return $"http://127.0.0.1:{_port}{input.Path}";
    }

    public void SetWindow(double seconds)
    {
        if (Interlocked.Exchange(ref _seconds, seconds) <= seconds) return;
        // A heartbeat can remove permission during a long outage, when no write would trim the store.
        _ = Task.Run(() =>
        {
            lock (_data)
            {
                _rewind?.Trim(_ticks / (double)TicksPerSecond, Math.Min(seconds, Volatile.Read(ref _seconds)));
                NoteWindow();
            }
        });
    }

    public void Stop()
    {
        if (Interlocked.Exchange(ref _stopping, 1) != 0) return;
        _ = _stop.CancelAsync();
        _ = Task.Run(async () =>
        {
            try
            {
                // The viewer may move on before the worker has even bound the loopback socket.
                try { await _binding.ConfigureAwait(false); }
                catch (Exception) { /* The caller of StartAsync handles the failure. */ }
                try { _listener?.Dispose(); } catch (SocketException) { }
                await Task.WhenAll(_accepting, _pumping).ConfigureAwait(false);
                await Task.WhenAll(_clients.Values).ConfigureAwait(false);
            }
            finally
            {
                lock (_data)
                {
                    _rewind?.Dispose();
                    _sending.Clear();
                }
                _http.Dispose();
                _stopped.TrySetResult();
            }
        });
    }

    public void Dispose() => Stop();

    private void Raise(LiveRelayEvent what)
    {
        if (!_stop.IsCancellationRequested) Raised?.Invoke(this, what);
    }

    private async Task PumpAsync(CancellationToken ct)
    {
        try
        {
            // A HEAD probe must not consume the start of the burst. A replacement decoder also waits
            // for the previous request to let go of this same session, off the UI thread.
            await Task.WhenAll(_first.Task, _previous).WaitAsync(ct).ConfigureAwait(false);
            var ends = new Queue<long>();
            LiveDirectFormat? format = null;
            var buffer = new byte[Block];
            var output = new ArrayBufferWriter<byte>(Block + 188);
            long run = 0;
            while (!ct.IsCancellationRequested)
            {
                using var reading = CancellationTokenSource.CreateLinkedTokenSource(ct);
                lock (_data) _reading = reading;
                try
                {
                    var token = reading.Token;
                    using var idle = CancellationTokenSource.CreateLinkedTokenSource(token);
                    idle.CancelAfter(TimeSpan.FromSeconds(20));
                    using var response = await PlaybackDeliveryHttp.SendAsync(_http, _stream,
                        target => PlaybackDeliveryHttp.CreateRequest(HttpMethod.Get, target, _origin), idle.Token).ConfigureAwait(false);
                    idle.CancelAfter(Timeout.InfiniteTimeSpan);
                    switch (response.StatusCode)
                    {
                        case HttpStatusCode.Gone:
                            Raise(LiveRelayEvent.SessionGone);
                            return;
                        case HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed or HttpStatusCode.NotImplemented:
                            Raise(LiveRelayEvent.DirectUnavailable);
                            return;
                        case HttpStatusCode.ServiceUnavailable:
                            var after = response.Headers.RetryAfter;
                            var delay = after?.Delta ?? (after?.Date - _time.GetUtcNow()) ?? TimeSpan.FromSeconds(1);
                            await Task.Delay(delay > TimeSpan.Zero ? delay : TimeSpan.FromSeconds(1), _time, token).ConfigureAwait(false);
                            continue;
                        case HttpStatusCode.OK: break;
                        default:
                            Raise(LiveRelayEvent.SessionGone);
                            return;
                    }
                    using var body = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
                    var first = _ticks;
                    var media = new LiveDirectTransport(first);
                    var retimer = new LiveTsRetimer(null, stamp => first - stamp);
                    var began = _time.GetTimestamp();
                    run++;
                    while (true)
                    {
                        idle.CancelAfter(TimeSpan.FromSeconds(20));
                        var count = await body.ReadAsync(buffer, idle.Token).ConfigureAwait(false);
                        idle.CancelAfter(Timeout.InfiniteTimeSpan);
                        if (count == 0) break;
                        output.ResetWrittenCount();
                        retimer.Write(buffer.AsSpan(0, count), output);
                        if (retimer.Failed)
                        {
                            Raise(LiveRelayEvent.NoPicture);
                            return;
                        }
                        var cuts = media.Scan(output.WrittenSpan);
                        if (!media.HasPicture && _time.GetElapsedTime(began).TotalSeconds >= 10)
                        {
                            Raise(LiveRelayEvent.NoPicture);
                            return;
                        }
                        if (output.WrittenCount == 0) continue;
                        if (media.Format is { } program)
                        {
                            if (format != null && program != format)
                            {
                                Raise(LiveRelayEvent.EpochRetired);
                                return;
                            }
                            format = program;
                        }
                        var elapsed = _time.GetElapsedTime(began).TotalSeconds;
                        lock (_data)
                        {
                            token.ThrowIfCancellationRequested();
                            _ticks = media.EndTicks;
                            // What arrived faster than live is the source's buffer. Never skip to the
                            // last few seconds of a burst. Retain it through an automatic redial.
                            if (elapsed <= 10) _holdBack = Math.Max(_holdBack, (_ticks - first) / (double)TicksPerSecond - elapsed);
                            Append(output.WrittenSpan, cuts, media.End, run);
                        }
                        if (media.HasCaptions && !_captions)
                        {
                            _captions = true;
                            Raise(LiveRelayEvent.Captions);
                        }
                        if (media.End - _announced >= 0.5)
                        {
                            _announced = media.End;
                            Raise(LiveRelayEvent.Advanced);
                        }
                    }
                    // A partial last packet belongs to the old body. The new one starts with fresh tables.
                }
                catch (Exception error) when (error is OperationCanceledException or IOException or HttpRequestException)
                {
                    if (reading.IsCancellationRequested) continue;
                }
                finally { lock (_data) _reading = null; }

                if (reading.IsCancellationRequested) continue;
                var now = _time.GetTimestamp();
                while (ends.TryPeek(out var at) && _time.GetElapsedTime(at, now).TotalSeconds >= 60) ends.Dequeue();
                ends.Enqueue(now);
                if (ends.Count >= 3)
                {
                    Raise(LiveRelayEvent.NoPicture);
                    return;
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception) { Raise(LiveRelayEvent.NoPicture); }
    }

    private void Append(ReadOnlySpan<byte> bytes, IReadOnlyList<LiveDirectCut> cuts, double end, long run)
    {
        var seconds = Volatile.Read(ref _seconds);
        if (seconds > 0) _rewind ??= new(_directory());
        _rewind?.Append(_next, bytes, cuts, end, seconds);
        _sending.Enqueue(new(_next, bytes.ToArray(), end, run));
        _next += bytes.Length;
        while (_sending.Count > 1 && _next - _sending.Peek().Offset > InFlight) _sending.Dequeue();
        NoteWindow();
        _changed.TrySetResult();
        _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private void NoteWindow()
    {
        var end = _ticks / (double)TicksPerSecond;
        var start = _rewind?.Start ?? Math.Max(LiveTimelineMap.FirstStart, end - _holdBack);
        _window = new(start, end, 1, _holdBack, true) { Direct = true };
    }

    private async Task AcceptAsync(TcpListener listener, CancellationToken ct)
    {
        var id = 0;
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
                var number = ++id;
                var serving = ServeAsync(client, ct);
                _clients[number] = serving;
                _ = serving.ContinueWith(_ => _clients.TryRemove(number, out var _), CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }
            catch (Exception) when (ct.IsCancellationRequested) { return; }
            catch (SocketException) { Raise(LiveRelayEvent.SessionGone); return; }
        }
    }

    private async Task ServeAsync(TcpClient client, CancellationToken ct)
    {
        using (client)
        try
        {
            client.NoDelay = true;
            var stream = client.GetStream();
            var request = await LoopbackPlaybackRequest.ReadAsync(stream, ct).ConfigureAwait(false);
            var input = Volatile.Read(ref _input);
            if (request == null || input == null || request.Target != input.Path)
            {
                await HeaderAsync(stream, 404, "Not Found", null, 0, ct).ConfigureAwait(false);
                return;
            }
            if (request.Method == "HEAD")
            {
                await HeaderAsync(stream, 200, "OK", "video/mp2t", null, ct).ConfigureAwait(false);
                return;
            }
            if (request.Method != "GET" || Interlocked.Exchange(ref input.Opened, 1) != 0)
            {
                await HeaderAsync(stream, 405, "Method Not Allowed", null, 0, ct).ConfigureAwait(false);
                return;
            }
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, input.Replaced.Token);
            var token = linked.Token;
            await HeaderAsync(stream, 200, "OK", "video/mp2t", null, token).ConfigureAwait(false);
            long offset;
            byte[]? tables = null;
            lock (_data)
            {
                token.ThrowIfCancellationRequested();
                if (input.Seconds is { } at && Volatile.Read(ref _seconds) > 0 && _rewind?.At(at) is { } saved)
                    (offset, tables) = saved;
                else
                {
                    // A new live request is a deliberate handover. Cancel the old response and let
                    // the one pump dispose it and redial. A seek never takes this path.
                    offset = _next;
                    _sending.Clear();
                    _holdBack = 0;
                    if (!_first.TrySetResult() && _reading != null) _ = _reading.CancelAsync();
                }
            }
            if (tables != null) await stream.WriteAsync(tables, token).ConfigureAwait(false);
            var buffer = new byte[Block];
            while (!token.IsCancellationRequested)
            {
                Task? more = null;
                Batch? batch = null;
                var size = 0;
                lock (_data)
                {
                    token.ThrowIfCancellationRequested();
                    while (_sending.TryPeek(out var old) && old.Offset + old.Data.Length <= offset) _sending.Dequeue();
                    if (_sending.TryPeek(out var next) && next.Offset <= offset)
                    {
                        batch = _sending.Dequeue();
                    }
                    else if (offset < _next && Volatile.Read(ref _seconds) > 0)
                        size = _rewind?.Read(offset, buffer) ?? 0;
                    if (batch == null && size == 0)
                    {
                        // The paused reader can have fallen off a shortened window. Never pin it.
                        if (_sending.TryPeek(out var head)) { offset = head.Offset; continue; }
                        offset = _next;
                        more = _changed.Task;
                    }
                }
                if (more != null)
                {
                    await more.WaitAsync(token).ConfigureAwait(false);
                    continue;
                }
                if (batch != null)
                {
                    var part = batch.Data.AsMemory((int)(offset - batch.Offset));
                    await stream.WriteAsync(part, token).ConfigureAwait(false);
                    offset += part.Length;
                    Delivered(batch);
                }
                else
                {
                    await stream.WriteAsync(buffer.AsMemory(0, size), token).ConfigureAwait(false);
                    offset += size;
                }
            }
        }
        catch (Exception error) when (error is OperationCanceledException or IOException or SocketException or ObjectDisposedException)
        {
            // The decoder went away, generally because another file was loaded.
        }
    }

    private void Delivered(Batch batch)
    {
        lock (_delivered)
        {
            if (_delivery.Generation != batch.Run)
            {
                _delivery = new(batch.Run, 0, 1, false);
                _sent = Math.Max(_sent, LiveTimelineMap.FirstStart);
            }
            if (batch.End <= _sent) return;
            Interlocked.Increment(ref _pictures);
            _delivery = _delivery with { Seconds = _delivery.Seconds + (batch.End - _sent) };
            _sent = batch.End;
        }
    }
}
