using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace SiloPlayer.Core.Services;

public sealed class DirectStreamProxy : IDisposable
{
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private readonly DirectStreamRelay _relay;
    private readonly HttpClient _httpClient;
    private readonly bool _ownsHttpClient;
    private readonly bool _supportsRanges;
    private readonly Action<string> _log;
    private readonly string _routeToken = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
    private readonly ConcurrentDictionary<int, Task> _clientTasks = new();
    private Task? _acceptLoopTask;
    private string? _localUrl;
    private int _nextClientTaskId;
    private bool _disposed;

    public DirectStreamProxy(
        string remoteStreamUrl,
        Uri serverOrigin,
        Func<string?> accessTokenProvider,
        Action<string>? log = null,
        HttpClient? httpClient = null,
        bool supportsRanges = true,
        HttpMessageHandler? mediaHandler = null)
    {
        if (string.IsNullOrWhiteSpace(remoteStreamUrl))
            throw new ArgumentException("Remote stream URL is required.", nameof(remoteStreamUrl));
        ArgumentNullException.ThrowIfNull(accessTokenProvider);
        var remoteUri = new Uri(remoteStreamUrl, UriKind.Absolute);
        if (!PlaybackDeliveryUrl.IsHttpUrl(remoteUri))
            throw new ArgumentException("Remote stream must be an HTTP or HTTPS URL.", nameof(remoteStreamUrl));

        _listener = new TcpListener(IPAddress.Loopback, 0);
        _log = log ?? AppendDefaultLog;
        // mediaHandler: a direct session's media handler (owned); null keeps today's client exactly.
        _httpClient = httpClient ?? CreateHttpClient(mediaHandler);
        _ownsHttpClient = httpClient is null;
        _supportsRanges = supportsRanges;

        _relay = new DirectStreamRelay(
            _httpClient,
            remoteUri,
            accessTokenProvider,
            _log,
            supportsRanges: supportsRanges,
            serverOrigin: serverOrigin);
    }

    /// <summary>Gets the elapsed time of the active upstream byte-range reconnect.</summary>
    public TimeSpan? RecoveryElapsed => _relay.RecoveryElapsed;
    public MediaRecoveryMeter? RecoveryMeter { get => _relay.RecoveryMeter; set => _relay.RecoveryMeter = value; }

    public string Start()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (_localUrl is not null)
            return _localUrl;

        _listener.Start();
        var port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _localUrl = $"http://127.0.0.1:{port}/stream?k={_routeToken}";
        _acceptLoopTask = Task.Run(AcceptLoopAsync);
        _log($"Direct stream proxy listening on port {port}");
        return _localUrl;
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        _cts.Cancel();

        try
        {
            _listener.Stop();
        }
        catch
        {
        }

        // Do not dispose the CTS or HttpClient while accepted requests are still
        // unwinding. Cleanup is deliberately asynchronous so closing the player
        // cannot block the UI thread on a stalled network operation.
        _ = CleanupAsync(_acceptLoopTask);

        _log("Direct stream proxy stopped");
    }

    private async Task AcceptLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            try
            {
                var client = await _listener.AcceptTcpClientAsync(_cts.Token);
                if (_clientTasks.Count >= LoopbackPlaybackRequest.MaxActiveClients)
                {
                    client.Dispose();
                    continue;
                }
                var taskId = Interlocked.Increment(ref _nextClientTaskId);
                var task = HandleClientAsync(client, _cts.Token);
                _clientTasks[taskId] = task;
                _ = ObserveClientAsync(taskId, task);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (SocketException ex) when (_cts.IsCancellationRequested)
            {
                _log($"Direct stream proxy accept stopped: {ex.SocketErrorCode}");
                break;
            }
            catch (Exception ex)
            {
                _log($"Direct stream proxy accept failed: {ex.GetType().Name}: {ex.Message}");
            }
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken cancellationToken)
    {
        using var _ = client;

        try
        {
            client.NoDelay = true;
            using var stream = client.GetStream();
            var request = await LoopbackPlaybackRequest.ReadAsync(stream, cancellationToken);

            if (request is null)
            {
                await WriteSimpleResponseAsync(
                    stream,
                    HttpStatusCode.BadRequest,
                    "Bad Request",
                    cancellationToken);
                return;
            }

            var isGet = string.Equals(request.Method, "GET", StringComparison.OrdinalIgnoreCase);
            var isHead = string.Equals(request.Method, "HEAD", StringComparison.OrdinalIgnoreCase);
            if (!isGet && !isHead)
            {
                await WriteSimpleResponseAsync(
                    stream,
                    HttpStatusCode.MethodNotAllowed,
                    "Method Not Allowed",
                    cancellationToken,
                    allow: "GET, HEAD");
                return;
            }

            var queryStart = request.Target.IndexOf('?');
            if (queryStart < 0 ||
                !request.Target.AsSpan(0, queryStart).Equals("/stream", StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(GetQueryParameter(request.Target[(queryStart + 1)..], "k"), _routeToken, StringComparison.Ordinal))
            {
                await WriteSimpleResponseAsync(
                    stream,
                    HttpStatusCode.NotFound,
                    "Not Found",
                    cancellationToken,
                    headOnly: isHead);
                return;
            }

            string? rangeHeader = null;
            if (_supportsRanges)
                request.Headers.TryGetValue("range", out rangeHeader);

            var responseStarted = false;
            try
            {
                await _relay.RelayAsync(
                    stream,
                    rangeHeader,
                    (headers, ct) =>
                    {
                        responseStarted = true;
                        return WriteHeadersAsync(stream, headers, ct);
                    },
                    cancellationToken,
                    headOnly: isHead);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _log($"Direct stream proxy relay failed: {ex.GetType().Name}: {ex.Message}");
                if (!responseStarted)
                {
                    await WriteSimpleResponseAsync(
                        stream,
                        HttpStatusCode.BadGateway,
                        "Upstream media stream unavailable",
                        cancellationToken,
                        headOnly: isHead);
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (IOException)
        {
            // mpv closes and reopens local connections during seeks and stop operations.
        }
        catch (Exception ex)
        {
            _log($"Direct stream proxy request failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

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

    private async Task CleanupAsync(Task? acceptLoopTask)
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

        if (_ownsHttpClient)
            _httpClient.Dispose();
        _cts.Dispose();
    }

    private static async Task WriteHeadersAsync(
        Stream stream,
        DirectStreamRelayHeaders headers,
        CancellationToken cancellationToken)
    {
        var builder = new StringBuilder();
        builder.Append("HTTP/1.1 ")
            .Append((int)headers.StatusCode)
            .Append(' ')
            .Append(string.IsNullOrWhiteSpace(headers.ReasonPhrase) ? headers.StatusCode : headers.ReasonPhrase)
            .Append("\r\n");
        builder.Append("Connection: close\r\n");

        if (!string.IsNullOrWhiteSpace(headers.ContentType))
            builder.Append("Content-Type: ").Append(headers.ContentType).Append("\r\n");
        if (headers.ContentLength.HasValue)
            builder.Append("Content-Length: ").Append(headers.ContentLength.Value).Append("\r\n");
        if (!string.IsNullOrWhiteSpace(headers.ContentRange))
            builder.Append("Content-Range: ").Append(headers.ContentRange).Append("\r\n");

        if (headers.AcceptRanges)
            builder.Append("Accept-Ranges: bytes\r\n");
        builder.Append("\r\n");

        var bytes = Encoding.ASCII.GetBytes(builder.ToString());
        await stream.WriteAsync(bytes, cancellationToken);
    }

    private static Task WriteSimpleResponseAsync(
        Stream stream,
        HttpStatusCode statusCode,
        string message,
        CancellationToken cancellationToken,
        bool headOnly = false,
        string? allow = null)
    {
        var body = Encoding.UTF8.GetBytes(message);
        var allowHeader = string.IsNullOrWhiteSpace(allow) ? "" : $"Allow: {allow}\r\n";
        var header = Encoding.ASCII.GetBytes(
            $"HTTP/1.1 {(int)statusCode} {message}\r\nConnection: close\r\n{allowHeader}Content-Length: {body.Length}\r\nContent-Type: text/plain; charset=utf-8\r\n\r\n");

        return WriteSimpleResponseAsync(stream, header, headOnly ? null : body, cancellationToken);
    }

    private static async Task WriteSimpleResponseAsync(
        Stream stream,
        byte[] header,
        byte[]? body,
        CancellationToken cancellationToken)
    {
        await stream.WriteAsync(header, cancellationToken);
        if (body is not null)
            await stream.WriteAsync(body, cancellationToken);
    }

    private static HttpClient CreateHttpClient(HttpMessageHandler? mediaHandler)
    {
        return new HttpClient(mediaHandler ?? PlaybackDeliveryHttp.CreateHandler())
        {
            Timeout = Timeout.InfiniteTimeSpan
        };
    }

    private static string? GetQueryParameter(string query, string name)
    {
        foreach (var part in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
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

    private static void AppendDefaultLog(string message)
    {
        LocalLog.AppendLine("direct_stream_proxy.txt", message);
    }
}
