using System.Buffers;
using System.Collections;
using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using SiloPlayer.Core.Services;

namespace SiloPlayer.Services;

/// <summary>
/// Loopback HTTP proxy used by mpv for integrated and distributed HLS playback.
/// Every playlist URI remains on the loopback origin so access-token rotation,
/// nested playlists, byte ranges, init segments, and signed node URLs share one
/// deterministic transport path.
/// </summary>
public sealed class HlsProxy : IDisposable
{
    private const int CopyBufferSize = 128 * 1024;
    internal const int MaxPlaylistBytes = 64 * 1024 * 1024;
    private const int MaxResourceTableBytes = 128 * 1024 * 1024;
    private static readonly TimeSpan UpstreamIdleTimeout = TimeSpan.FromSeconds(20);

    private static readonly Regex PlaylistUriRegex = new(
        "URI=\"(?<uri>[^\"]+)\"",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private readonly Uri _remoteManifestUri;
    private readonly Uri? _authenticationOrigin;
    private readonly Func<string?> _accessTokenProvider;
    private readonly HttpClient _http;
    private readonly string _routeToken = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
    private enum ResourceKind { Other, Variant, MediaSegment, Subtitle }
    private sealed class MediaPlaylist(string id)
    {
        public string Id { get; } = id;
        public List<double> SegmentStarts { get; } = [];
        public BitArray? DeliveredSegments { get; set; }
        public Dictionary<int, (long Total, long Count)> DeliveredPrefixes { get; } = [];
        public int? LastSegment { get; set; }
    }
    private readonly record struct SegmentLocation(MediaPlaylist Playlist, int Index);
    private readonly record struct Resource(string Url, ResourceKind Kind, SegmentLocation? Segment);
    private readonly Dictionary<string, Resource> _resources = new(StringComparer.Ordinal);
    private string? _primaryVariantUrl;
    private MediaPlaylist? _primaryTimeline;
    private string? _manifestUrl;
    private int _resourceTableBytes;
    private readonly ConcurrentDictionary<int, Task> _clientTasks = new();
    private TcpListener? _listener;
    private CancellationTokenSource? _cts;
    private Task? _acceptLoopTask;
    private int _port;
    private int _nextClientTaskId;
    private bool _started;
    private bool _everStarted;
    private bool _disposed;
    public MediaRecoveryMeter? RecoveryMeter { get; set; }

    public HlsProxy(string remoteManifestUrl)
        : this(remoteManifestUrl, null, static () => null)
    {
    }

    public HlsProxy(string remoteManifestUrl, Uri? serverOrigin, Func<string?> accessTokenProvider)
        : this(remoteManifestUrl, serverOrigin, accessTokenProvider, PlaybackDeliveryHttp.CreateHandler())
    {
    }

    /// <summary>
    /// <paramref name="handler"/> is owned by the proxy. A direct session passes its media handler here: it routes the
    /// session's media through the direct-connection gateway and everything else as before.
    /// </summary>
    internal HlsProxy(string remoteManifestUrl, Uri? serverOrigin, Func<string?> accessTokenProvider, HttpMessageHandler handler)
    {
        if (!Uri.TryCreate(remoteManifestUrl, UriKind.Absolute, out var remoteManifestUri) ||
            !PlaybackDeliveryUrl.IsHttpUrl(remoteManifestUri))
        {
            throw new ArgumentException(
                "The remote HLS manifest must be an absolute HTTP or HTTPS URL.",
                nameof(remoteManifestUrl));
        }

        // Match the WebUI's quality-switch contract: every new HLS transport
        // gets a unique root manifest URL. Reusing /master.m3u8 for the same
        // session can let a CDN briefly return the previous playlist, causing
        // its opening 2-second segments to play and then repeat after refresh.
        _remoteManifestUri = AddManifestCacheBuster(remoteManifestUri);
        _authenticationOrigin = serverOrigin;
        _accessTokenProvider = accessTokenProvider ?? throw new ArgumentNullException(nameof(accessTokenProvider));
        _http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
    }

    public string Start()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_everStarted)
            throw new InvalidOperationException("The HLS proxy has already been started.");

        var cts = new CancellationTokenSource();
        var listener = new TcpListener(IPAddress.Loopback, 0);
        try
        {
            listener.Start();
        }
        catch
        {
            listener.Dispose();
            cts.Dispose();
            throw;
        }

        _cts = cts;
        _listener = listener;
        _port = ((IPEndPoint)listener.LocalEndpoint).Port;
        _started = true;
        _everStarted = true;
        var manifestUrl = $"http://127.0.0.1:{_port}/master.m3u8?k={_routeToken}";
        _manifestUrl = manifestUrl;
        _acceptLoopTask = AcceptLoopAsync(listener, cts.Token);
        Log($"Started on port {_port}");
        return manifestUrl;
    }

    public void Stop()
    {
        if (!_started)
            return;

        _started = false;
        _cts?.Cancel();
        lock (_resources)
        {
            _manifestUrl = null;
            _primaryTimeline = null;
        }
        try { _listener?.Stop(); } catch { }
        try { (_listener as IDisposable)?.Dispose(); } catch { }
        _listener = null;
    }

    private async Task AcceptLoopAsync(TcpListener listener, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var client = await listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
                if (_clientTasks.Count >= LoopbackPlaybackRequest.MaxActiveClients)
                {
                    client.Dispose();
                    continue;
                }
                var taskId = Interlocked.Increment(ref _nextClientTaskId);
                var task = HandleClientAsync(client, ct);
                _clientTasks[taskId] = task;
                _ = ObserveClientAsync(taskId, task);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (ObjectDisposedException) { break; }
            catch (Exception ex)
            {
                Log($"Accept error: {LocalLog.RedactDiagnosticText(ex.Message)}");
                if (!ct.IsCancellationRequested)
                    await Task.Delay(100, ct).ConfigureAwait(false);
            }
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken ct)
    {
        try
        {
            using (client)
            {
                // HLS consists of many small playlist/init/segment responses.
                // Avoid Nagle-delaying the loopback hop between mpv and the
                // proxy, especially during startup and after a seek.
                client.NoDelay = true;
                client.SendTimeout = 60_000;
                var stream = client.GetStream();
                var request = await LoopbackPlaybackRequest.ReadAsync(stream, ct).ConfigureAwait(false);
                if (request == null)
                {
                    await WriteResponseAsync(stream, 400, "Bad Request", "text/plain", null, false, ct).ConfigureAwait(false);
                    return;
                }

                if (!string.Equals(request.Method, "GET", StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(request.Method, "HEAD", StringComparison.OrdinalIgnoreCase))
                {
                    await WriteResponseAsync(stream, 405, "Method Not Allowed", "text/plain", null, false, ct).ConfigureAwait(false);
                    return;
                }

                var headOnly = string.Equals(request.Method, "HEAD", StringComparison.OrdinalIgnoreCase);
                var remoteUrl = ResolveRemoteUrl(request.Target, out var resource);
                if (remoteUrl == null)
                {
                    await WriteResponseAsync(stream, 404, "Not Found", "text/plain", null, headOnly, ct).ConfigureAwait(false);
                    return;
                }

                request.Headers.TryGetValue("Range", out var range);
                await ServeRemoteAsync(client.Client, stream, remoteUrl, resource, range, headOnly, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (IOException) { }
        catch (Exception ex) { Log($"Client error: {LocalLog.RedactDiagnosticText(ex.Message)}"); }
    }

    private async Task ServeRemoteAsync(
        Socket client,
        NetworkStream stream,
        Uri remoteUri,
        Resource resource,
        string? range,
        bool headOnly,
        CancellationToken ct)
    {
        var kind = resource.Kind;
        // Keep retries bound to the adoption that opened this local request.
        var meter = headOnly || kind == ResourceKind.Subtitle ? null : RecoveryMeter;
        void ReportMediaTrouble()
        {
            if (meter != null && ReferenceEquals(meter, RecoveryMeter) && !ct.IsCancellationRequested &&
                !IsDownstreamDisconnected(client)) meter.ReportMediaTrouble();
        }

        for (var attempt = 0; attempt < 15 && !ct.IsCancellationRequested; attempt++)
        {
            if (attempt > 0 && IsDownstreamDisconnected(client))
                return;
            var responseStarted = false;
            try
            {
                using var headerDeadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                headerDeadline.CancelAfter(TimeSpan.FromSeconds(60));
                using var response = await PlaybackDeliveryHttp.SendAsync(_http, remoteUri,
                    destination => CreateUpstreamRequest(destination, range), headerDeadline.Token).ConfigureAwait(false);
                var effectiveRemoteUri = response.RequestMessage!.RequestUri!;

                if (!response.IsSuccessStatusCode) ReportMediaTrouble();
                if (ShouldRetryStatus(response.StatusCode) && attempt < 14)
                {
                    if (attempt == 0)
                    {
                        Log(
                            $"HTTP {(int)response.StatusCode} waiting for {PlaybackUrlRedactor.Redact(effectiveRemoteUri.AbsoluteUri)}");
                    }

                    await Task.Delay(GetStatusRetryDelay(response.StatusCode), ct).ConfigureAwait(false);
                    continue;
                }

                if (!response.IsSuccessStatusCode)
                {
                    var errorHeaders = GetForwardHeaders(response);
                    responseStarted = true;
                    await WriteResponseHeaderAsync(
                        stream,
                        (int)response.StatusCode,
                        response.ReasonPhrase ?? "Error",
                        response.Content.Headers.ContentType?.MediaType,
                        null,
                        errorHeaders,
                        ct).ConfigureAwait(false);
                    return;
                }

                var contentType = response.Content.Headers.ContentType?.MediaType ?? "application/octet-stream";
                if (IsPlaylist(effectiveRemoteUri.AbsoluteUri, contentType))
                {
                    var playlist = await ReadPlaylistWithIdleTimeoutAsync(response.Content, ct)
                        .ConfigureAwait(false);
                    var rewritten = RewritePlaylist(playlist, effectiveRemoteUri, remoteUri, kind);
                    var body = Encoding.UTF8.GetBytes(rewritten);
                    responseStarted = true;
                    await WriteResponseAsync(
                        stream,
                        (int)response.StatusCode,
                        response.ReasonPhrase ?? "OK",
                        "application/vnd.apple.mpegurl",
                        body,
                        headOnly,
                        ct).ConfigureAwait(false);
                    return;
                }

                var extraHeaders = GetForwardHeaders(response);
                var contentLength = response.Content.Headers.ContentLength;
                var contentRange = response.Content.Headers.ContentRange;
                long? rangeLength = response.StatusCode == HttpStatusCode.PartialContent &&
                    contentRange is { From: long from, To: long to, Length: long length } &&
                    contentRange.Unit.Equals("bytes", StringComparison.OrdinalIgnoreCase) && from <= to && to < length &&
                    (contentLength == null || contentLength == to - from + 1) ? to - from + 1 : null;
                var wholeSegment = (response.StatusCode == HttpStatusCode.OK && contentRange == null) ||
                    (rangeLength != null && rangeLength == contentRange?.Length);
                // Keep known lengths so mpv can resume an interrupted body with Range.
                // Only expose the final byte (or empty headers) after accounting.
                var tracked = !headOnly && (wholeSegment || rangeLength != null) && resource.Segment?.Playlist.DeliveredSegments != null;
                var chunked = tracked && contentLength == null;
                var expectedLength = chunked ? rangeLength : (tracked ? contentLength : null);
                if (chunked) extraHeaders["Transfer-Encoding"] = "chunked";

                Task SendHeadersAsync()
                {
                    responseStarted = true;
                    return WriteResponseHeaderAsync(stream, (int)response.StatusCode, response.ReasonPhrase ?? "OK",
                        contentType, contentLength, extraHeaders, ct);
                }
                if (!tracked || contentLength != 0) await SendHeadersAsync().ConfigureAwait(false);
                if (!headOnly)
                {
                    await using var remoteStream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                    using var sample = kind == ResourceKind.MediaSegment && !effectiveRemoteUri.IsLoopback
                        ? meter?.BeginResponse(isSegment: wholeSegment) : null;
                    var (copied, lastByte) = await CopyWithIdleTimeoutAsync(remoteStream, stream, ct, sample, chunked,
                        expectedLength, tracked && resource.Segment is { } interrupted
                            ? count => RecordSegmentResponse(response, interrupted, count, ct, complete: false)
                            : null).ConfigureAwait(false);
                    sample?.Complete();
                    if (tracked && resource.Segment is { } segment)
                    {
                        RecordSegmentResponse(response, segment, copied, ct, complete: true);
                        if (chunked) await stream.WriteAsync("0\r\n\r\n"u8.ToArray(), ct).ConfigureAwait(false);
                        else if (contentLength == 0) await SendHeadersAsync().ConfigureAwait(false);
                        else await stream.WriteAsync(new byte[] { lastByte }, ct).ConfigureAwait(false);
                    }
                }
                return;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (IOException) when (!responseStarted)
            {
                ReportMediaTrouble();
                throw;
            }
            catch (InvalidDataException ex)
            {
                Log(ex.Message);
                await WriteResponseAsync(stream, 502, "Bad Gateway", "text/plain", null, headOnly, ct)
                    .ConfigureAwait(false);
                return;
            }
            catch (global::SiloPlayer.Core.Services.DirectConnections.DirectMediaPathUnavailableException ex)
            {
                // The direct path is unavailable: never retried here. The session's transport already raised the
                // event that replans (automatic) or stops (direct_only) playback.
                Log($"Direct path unavailable ({ex.Reason}); not retried");
                if (!responseStarted)
                    await WriteResponseAsync(stream, 502, "Bad Gateway", "text/plain", null, headOnly, ct).ConfigureAwait(false);
                return;
            }
            catch (OperationCanceledException ex)
            {
                ReportMediaTrouble();
                if (responseStarted)
                    return;
                if (attempt >= 14)
                {
                    Log($"HTTP timeout after {attempt + 1} attempts: {LocalLog.RedactDiagnosticText(ex.Message)}");
                    await WriteResponseAsync(stream, 504, "Gateway Timeout", "text/plain", null, headOnly, ct)
                        .ConfigureAwait(false);
                    return;
                }

                Log($"HTTP timeout: {LocalLog.RedactDiagnosticText(ex.Message)}; retry {attempt + 1}");
                await Task.Delay(TimeSpan.FromSeconds(2), ct).ConfigureAwait(false);
            }
            catch (HttpRequestException ex)
            {
                ReportMediaTrouble();
                if (responseStarted)
                    return;
                if (attempt >= 14)
                {
                    Log($"HTTP failure after {attempt + 1} attempts: {LocalLog.RedactDiagnosticText(ex.Message)}");
                    await WriteResponseAsync(stream, 502, "Bad Gateway", "text/plain", null, headOnly, ct)
                        .ConfigureAwait(false);
                    return;
                }

                Log($"HTTP error: {LocalLog.RedactDiagnosticText(ex.Message)}; retry {attempt + 1}");
                await Task.Delay(TimeSpan.FromSeconds(2), ct).ConfigureAwait(false);
            }
            catch (TimeoutException ex)
            {
                ReportMediaTrouble();
                // Headers may already be visible to mpv, so the current local
                // response cannot be replaced safely. Close it promptly; mpv
                // will request the segment again and the stall watchdog remains
                // available if the upstream outage persists.
                Log($"Upstream media body stalled: {LocalLog.RedactDiagnosticText(ex.Message)}");
                if (responseStarted)
                    return;
                if (attempt >= 14)
                    return;
                await Task.Delay(TimeSpan.FromSeconds(2), ct).ConfigureAwait(false);
            }
        }

        await WriteResponseAsync(stream, 404, "Not Found", "text/plain", null, headOnly, ct).ConfigureAwait(false);
    }

    private HttpRequestMessage CreateUpstreamRequest(Uri destination, string? range)
    {
        var request = PlaybackDeliveryHttp.CreateRequest(
            HttpMethod.Get, destination, _authenticationOrigin, _accessTokenProvider);
        if (!string.IsNullOrWhiteSpace(range) && RangeHeaderValue.TryParse(range, out var parsedRange))
            request.Headers.Range = parsedRange;
        if (IsPlaylistUrl(request.RequestUri))
        {
            request.Headers.CacheControl = new CacheControlHeaderValue
            {
                NoCache = true,
                NoStore = true,
            };
        }
        return request;
    }

    private static bool IsDownstreamDisconnected(Socket client)
    {
        if (!client.Poll(0, SelectMode.SelectRead))
            return false;

        // mpv keeps its send side open while waiting for a response. TCP cannot
        // distinguish its graceful close from a send-side half-close, so EOF
        // also ends retries on this loopback endpoint.
        Span<byte> probe = stackalloc byte[1];
        var received = client.Receive(probe, SocketFlags.Peek, out var error);
        return (error == SocketError.Success && received == 0)
            || error is SocketError.ConnectionReset or SocketError.ConnectionAborted
            or SocketError.NetworkReset or SocketError.NotConnected;
    }

    private static async Task<(long Copied, byte LastByte)> CopyWithIdleTimeoutAsync(
        Stream input,
        Stream output,
        CancellationToken ct,
        MediaRecoveryMeter.Response? sample,
        bool chunked,
        long? expectedLength,
        Action<long>? onInterrupted)
    {
        long copied = 0;
        long forwarded = 0;
        byte lastByte = 0;
        var buffer = ArrayPool<byte>.Shared.Rent(CopyBufferSize);
        // Reserve eight hex digits and two CRLFs so framing needs no extra
        // allocations or socket writes, and the meter sees all backpressure.
        var payload = chunked ? buffer.AsMemory(10, CopyBufferSize - 12) : buffer.AsMemory(0, CopyBufferSize);
        using var idleCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        try
        {
            while (true)
            {
                int read;
                idleCts.CancelAfter(UpstreamIdleTimeout);
                try
                {
                    read = await input.ReadAsync(payload, idleCts.Token).ConfigureAwait(false);
                    // A downstream write is not time spent waiting for upstream.
                    idleCts.CancelAfter(Timeout.InfiniteTimeSpan);
                    idleCts.Token.ThrowIfCancellationRequested();
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    throw new TimeoutException(
                        $"No HLS media data arrived for {UpstreamIdleTimeout.TotalSeconds:0} seconds.");
                }
                catch (IOException ex)
                {
                    // Only the upstream read failed. A loopback write failure
                    // below is usually mpv abandoning a segment during a seek.
                    throw new HttpRequestException("HLS media read failed.", ex);
                }

                if (read == 0)
                    break;

                sample?.Read(read);
                copied += read;
                if (expectedLength is long expected)
                {
                    if (copied > expected) throw new HttpRequestException("Oversized HLS segment response.");
                    if (!chunked && copied == expected) lastByte = buffer[--read];
                    if (read == 0) continue;
                }
                if (chunked)
                {
                    read.TryFormat(buffer.AsSpan(0, 8), out _, "X8", CultureInfo.InvariantCulture);
                    "\r\n"u8.CopyTo(buffer.AsSpan(8));
                    "\r\n"u8.CopyTo(buffer.AsSpan(10 + read));
                }
                var write = output.WriteAsync(buffer.AsMemory(0, chunked ? read + 12 : read), ct);
                if (sample != null && !write.IsCompletedSuccessfully) sample.MarkBackpressure();
                await write.ConfigureAwait(false);
                forwarded += read;
            }

            if (expectedLength is long length && copied != length)
                throw new HttpRequestException("Incomplete HLS segment response.");
            await output.FlushAsync(ct).ConfigureAwait(false);
            return (copied, lastByte);
        }
        catch
        {
            if (forwarded > 0) onInterrupted?.Invoke(forwarded);
            throw;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static async Task<string> ReadPlaylistWithIdleTimeoutAsync(
        HttpContent content,
        CancellationToken ct)
    {
        using var idleCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        idleCts.CancelAfter(UpstreamIdleTimeout);
        try
        {
            return await ReadBoundedPlaylistAsync(content, MaxPlaylistBytes, idleCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException(
                $"No complete HLS playlist arrived for {UpstreamIdleTimeout.TotalSeconds:0} seconds.");
        }
    }

    internal static async Task<string> ReadBoundedPlaylistAsync(HttpContent content, int maxBytes, CancellationToken ct)
    {
        try
        {
            await content.LoadIntoBufferAsync(maxBytes, ct).ConfigureAwait(false);
            return await content.ReadAsStringAsync(ct).ConfigureAwait(false);
        }
        catch (HttpRequestException ex) when (ex.HttpRequestError == HttpRequestError.ConfigurationLimitExceeded)
        {
            throw new InvalidDataException("The HLS playlist exceeded the byte limit.", ex);
        }
    }

    internal bool HasConfirmedEndAt(string manifestUrl, double position)
    {
        lock (_resources)
        {
            return _manifestUrl == manifestUrl && double.IsFinite(position) &&
                _primaryTimeline is { LastSegment: int last, DeliveredSegments: { } delivered } timeline &&
                delivered[last] && position >= timeline.SegmentStarts[last];
        }
    }

    private void RecordSegmentResponse(HttpResponseMessage response, SegmentLocation segment, long copied, CancellationToken ct, bool complete)
    {
        lock (_resources)
        {
            if (ct.IsCancellationRequested || segment.Playlist.DeliveredSegments is not { } delivered)
                return;

            if (!response.Headers.TryGetValues("X-Silo-Last-Segment", out var values))
            {
                if (copied == 0 || delivered[segment.Index]) return;
                var range = response.Content.Headers.ContentRange;
                var start = range?.From ?? 0;
                var total = range?.Length ?? response.Content.Headers.ContentLength;
                var prefixes = segment.Playlist.DeliveredPrefixes;
                prefixes.TryGetValue(segment.Index, out var prefix);
                // A suffix alone is not proof. Only extend contiguous bytes of the same length.
                if (start > 0 && (prefix.Total != total || start > prefix.Count)) return;
                if (complete && (total == null || copied == total - start))
                {
                    delivered[segment.Index] = true;
                    prefixes.Remove(segment.Index);
                }
                else if (total is long length && copied < length - start &&
                    (prefix.Total != length || start + copied > prefix.Count))
                {
                    prefixes[segment.Index] = (length, start + copied);
                }
                return;
            }

            // Only a complete past-end response in this playlist can name the last real segment.
            if (complete && response.StatusCode == HttpStatusCode.OK &&
                int.TryParse(string.Join(',', values), NumberStyles.None, CultureInfo.InvariantCulture, out var last) &&
                last < segment.Index)
                segment.Playlist.LastSegment = last;
        }
    }

    private Uri? ResolveRemoteUrl(string target, out Resource resource)
    {
        resource = default;
        if (!Uri.TryCreate("http://127.0.0.1" + target, UriKind.Absolute, out var localUri))
            return null;
        if (!string.Equals(GetQueryParameter(localUri, "k"), _routeToken, StringComparison.Ordinal))
            return null;
        if (string.Equals(localUri.AbsolutePath, "/master.m3u8", StringComparison.OrdinalIgnoreCase))
            return _remoteManifestUri;
        if (!string.Equals(localUri.AbsolutePath, "/resource", StringComparison.OrdinalIgnoreCase))
            return null;

        var id = GetQueryParameter(localUri, "id");
        lock (_resources)
        {
            if (id == null || !_resources.TryGetValue(id, out resource)) return null;
            return new Uri(resource.Url);
        }
    }

    private string RewritePlaylist(string playlist, Uri playlistUri, Uri requestedUri, ResourceKind playlistKind)
    {
        var builder = new StringBuilder();
        var resources = new Dictionary<string, Resource>(StringComparer.Ordinal);
        var subtitles = playlistKind == ResourceKind.Subtitle;
        var root = requestedUri == _remoteManifestUri;
        var variant = false;
        // Scope routes to an immutable playlist snapshot, not just a segment URL.
        // Identical reloads share routes; live windows do not allocate VOD timelines.
        MediaPlaylist? timeline = null;
        if ((root || playlistKind == ResourceKind.Variant) &&
            playlist.Contains("#EXT-X-PLAYLIST-TYPE:VOD", StringComparison.Ordinal) &&
            playlist.Contains("#EXT-X-ENDLIST", StringComparison.Ordinal))
        {
            var digest = SHA256.HashData(System.Runtime.InteropServices.MemoryMarshal.AsBytes(playlist.AsSpan()));
            var identity = $"{requestedUri.AbsoluteUri}\n{playlistUri.AbsoluteUri}\n{Convert.ToHexString(digest)}";
            timeline = new(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity))));
        }
        var isVod = false;
        var hasEndList = false;
        var hasZeroSequence = true;
        var position = 0d;
        var duration = 0d;
        var segment = false;
        var byteRange = false;
        using var reader = new StringReader(playlist);
        while (reader.ReadLine() is { } line)
        {
            if (line.Length == 0)
            {
                builder.AppendLine();
            }
            else if (line[0] == '#')
            {
                if (line.StartsWith("#EXTINF:", StringComparison.Ordinal))
                {
                    segment = true;
                    if (timeline != null)
                    {
                        var value = line.AsSpan(8);
                        var comma = value.IndexOf(',');
                        if (comma >= 0) value = value[..comma];
                        if (!double.TryParse(value, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out duration))
                            duration = double.NaN;
                    }
                }
                if (line == "#EXT-X-PLAYLIST-TYPE:VOD") isVod = !subtitles;
                if (root && line.StartsWith("#EXT-X-STREAM-INF:", StringComparison.Ordinal)) variant = true;
                if (line == "#EXT-X-ENDLIST") hasEndList = true;
                if (line.StartsWith("#EXT-X-MEDIA-SEQUENCE:", StringComparison.Ordinal))
                    hasZeroSequence = line == "#EXT-X-MEDIA-SEQUENCE:0";
                if (line.StartsWith("#EXT-X-BYTERANGE:", StringComparison.Ordinal)) byteRange = true;
                var kind = subtitles || (line.StartsWith("#EXT-X-MEDIA:", StringComparison.Ordinal)
                    && line.Contains("TYPE=SUBTITLES", StringComparison.Ordinal))
                    ? ResourceKind.Subtitle : ResourceKind.Other;
                builder.AppendLine(PlaylistUriRegex.Replace(
                    line,
                    match => $"URI=\"{CreateLocalResourceUrl(match.Groups["uri"].Value, playlistUri, resources, kind)}\""));
            }
            else
            {
                var kind = subtitles ? ResourceKind.Subtitle : segment && !byteRange ? ResourceKind.MediaSegment :
                    variant ? ResourceKind.Variant : ResourceKind.Other;
                SegmentLocation? location = null;
                if (timeline != null && segment)
                {
                    if (kind == ResourceKind.MediaSegment) location = new(timeline, timeline.SegmentStarts.Count);
                    timeline.SegmentStarts.Add(position);
                    position = duration > 0 ? position + duration : double.NaN;
                }
                builder.AppendLine(CreateLocalResourceUrl(line, playlistUri, resources, kind, location));
                segment = byteRange = variant = false;
            }
            if (builder.Length > MaxPlaylistBytes)
                throw new InvalidDataException("The rewritten HLS playlist exceeded the size limit.");
        }

        // Encoded VOD starts at sequence zero on the player timeline. Live/remux windows
        // and incomplete timelines cannot resolve this response header reliably.
        if (timeline != null && isVod && hasEndList && hasZeroSequence && double.IsFinite(position))
            timeline.DeliveredSegments = new BitArray(timeline.SegmentStarts.Count);

        lock (_resources)
        {
            // Publish a complete playlist's routes together. A failed rewrite
            // cannot consume the remaining budget or invalidate playing media.
            var additionalBytes = resources.Where(pair => !_resources.ContainsKey(pair.Key))
                .Sum(pair => 256L + pair.Value.Url.Length * 2L);
            if (timeline != null && resources.Any(pair => pair.Value.Segment.HasValue &&
                (!_resources.TryGetValue(pair.Key, out var existing) || existing.Kind < pair.Value.Kind)))
                additionalBytes += 128L + timeline.Id.Length * 2L + timeline.SegmentStarts.Capacity * sizeof(double) + timeline.SegmentStarts.Count / 8;
            if (_resourceTableBytes + additionalBytes > MaxResourceTableBytes)
                throw new InvalidDataException("The HLS resource table exceeded the session limit.");

            MediaPlaylist? publishedTimeline = null;
            foreach (var (id, resource) in resources)
            {
                if (!_resources.TryGetValue(id, out var existing) || existing.Kind < resource.Kind)
                    _resources[id] = resource;
                // Identical reloads must keep using the original delivery bits.
                if (resource.Segment.HasValue) publishedTimeline ??= _resources[id].Segment?.Playlist;
            }
            _resourceTableBytes += (int)additionalBytes;

            // Only the root media playlist or a master's sole stream variant can
            // speak for playback. mpv does not tell us which of several it selected.
            if (root)
            {
                var variants = resources.Values.Where(r => r.Kind == ResourceKind.Variant).Take(2).ToArray();
                var primary = variants.Length == 1 ? variants[0].Url : null;
                if (primary != _primaryVariantUrl) _primaryTimeline = null;
                _primaryVariantUrl = primary;
            }
            if ((root && _primaryVariantUrl == null) || requestedUri.AbsoluteUri == _primaryVariantUrl)
                _primaryTimeline = publishedTimeline;
        }
        return builder.ToString();
    }

    private string CreateLocalResourceUrl(string value, Uri playlistUri,
        Dictionary<string, Resource> resources, ResourceKind kind, SegmentLocation? segment = null)
    {
        // Only http(s) addresses are fetched through this proxy. Anything else
        // stays as the playlist wrote it and never carries a credential.
        value = value.Trim();
        if (!Uri.TryCreate(playlistUri, value, out var remote) || !PlaybackDeliveryUrl.IsHttpUrl(remote))
            return value;

        // mpv may log playlist URLs. Keep upstream credentials inside this
        // proxy and expose only a route that expires when playback stops.
        var url = PlaybackDeliveryUrl.WithoutAccountToken(remote).AbsoluteUri;
        var key = segment is { } location ? $"{location.Playlist.Id}:{location.Index}" : url;
        var id = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
        if (!resources.TryGetValue(id, out var existing) || existing.Kind < kind)
            resources[id] = new(url, kind, segment);
        return "/resource?k=" + _routeToken + "&id=" + id;
    }

    private static string? GetQueryParameter(Uri uri, string name)
    {
        foreach (var part in uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var pieces = part.Split('=', 2);
            if (pieces.Length != 2)
                continue;

            try
            {
                if (string.Equals(Uri.UnescapeDataString(pieces[0]), name, StringComparison.Ordinal))
                    return Uri.UnescapeDataString(pieces[1]);
            }
            catch (UriFormatException)
            {
                return null;
            }
        }

        return null;
    }

    private static Dictionary<string, string> GetForwardHeaders(HttpResponseMessage response)
    {
        var headers = new Dictionary<string, string>();
        if (response.Content.Headers.ContentRange != null)
            headers["Content-Range"] = response.Content.Headers.ContentRange.ToString();
        if (response.Headers.AcceptRanges.Count > 0)
            headers["Accept-Ranges"] = string.Join(", ", response.Headers.AcceptRanges);
        return headers;
    }

    private static bool ShouldRetryStatus(HttpStatusCode statusCode) =>
        statusCode is HttpStatusCode.NotFound or
            HttpStatusCode.RequestTimeout or
            HttpStatusCode.TooManyRequests or
            HttpStatusCode.BadGateway or
            HttpStatusCode.ServiceUnavailable or
            HttpStatusCode.GatewayTimeout;

    private static TimeSpan GetStatusRetryDelay(HttpStatusCode statusCode) =>
        statusCode == HttpStatusCode.NotFound
            ? TimeSpan.FromSeconds(3)
            : TimeSpan.FromSeconds(1);

    private static bool IsPlaylist(string url, string contentType) =>
        url.Contains(".m3u8", StringComparison.OrdinalIgnoreCase) ||
        contentType.Contains("mpegurl", StringComparison.OrdinalIgnoreCase);

    private static bool IsPlaylistUrl(Uri? uri) =>
        uri?.AbsolutePath.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase) == true;

    private static Uri AddManifestCacheBuster(Uri manifestUri)
    {
        var builder = new UriBuilder(manifestUri);
        var query = builder.Query.TrimStart('?');
        var cacheBuster = "silo_v=" + DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + "-" +
            Convert.ToHexString(RandomNumberGenerator.GetBytes(6));
        builder.Query = string.IsNullOrEmpty(query) ? cacheBuster : query + "&" + cacheBuster;
        return builder.Uri;
    }

    private static async Task WriteResponseAsync(
        NetworkStream stream,
        int code,
        string reason,
        string? contentType,
        byte[]? body,
        bool headOnly,
        CancellationToken ct)
    {
        await WriteResponseHeaderAsync(
            stream,
            code,
            reason,
            contentType,
            body?.Length,
            null,
            ct).ConfigureAwait(false);
        if (!headOnly && body != null)
            await stream.WriteAsync(body, ct).ConfigureAwait(false);
    }

    private static async Task WriteResponseHeaderAsync(
        NetworkStream stream,
        int code,
        string reason,
        string? contentType,
        long? contentLength,
        IReadOnlyDictionary<string, string>? extraHeaders,
        CancellationToken ct)
    {
        var builder = new StringBuilder();
        builder.Append($"HTTP/1.1 {code} {reason}\r\n");
        if (contentType != null) builder.Append($"Content-Type: {contentType}\r\n");
        if (contentLength.HasValue) builder.Append($"Content-Length: {contentLength.Value}\r\n");
        if (extraHeaders != null)
        {
            foreach (var (name, value) in extraHeaders)
                builder.Append($"{name}: {value}\r\n");
        }
        builder.Append("Cache-Control: no-store\r\nConnection: close\r\n\r\n");
        await stream.WriteAsync(Encoding.ASCII.GetBytes(builder.ToString()), ct).ConfigureAwait(false);
    }

    private static void Log(string message) => LocalLog.AppendLine("hls_proxy.txt", message);

    private async Task ObserveClientAsync(int taskId, Task task)
    {
        try
        {
            await task.ConfigureAwait(false);
        }
        catch
        {
            // HandleClientAsync logs unexpected request failures itself.
        }
        finally
        {
            _clientTasks.TryRemove(taskId, out _);
        }
    }

    private async Task CleanupAsync(Task? acceptLoopTask, CancellationTokenSource? cts)
    {
        if (acceptLoopTask is not null)
        {
            try { await acceptLoopTask.ConfigureAwait(false); }
            catch { }
        }

        var tasks = _clientTasks.Values.ToArray();
        if (tasks.Length > 0)
        {
            try { await Task.WhenAll(tasks).ConfigureAwait(false); }
            catch { }
        }
        _clientTasks.Clear();

        _http.Dispose();
        cts?.Dispose();
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        Stop();
        _ = CleanupAsync(_acceptLoopTask, _cts);
        _cts = null;
        _acceptLoopTask = null;
    }

}
