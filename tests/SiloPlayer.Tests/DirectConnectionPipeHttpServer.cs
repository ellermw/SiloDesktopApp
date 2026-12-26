using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Text;
using SiloPlayer.Core.Services.DirectConnections;

namespace SiloPlayer.Tests;

internal sealed record DirectConnectionPipeRequest(string Method, string Target, string Version,
    IReadOnlyDictionary<string, string> Headers, int Connection);

internal sealed record DirectConnectionPipeResponse(int Status, string Reason, IReadOnlyList<(string Name, string Value)> Headers, byte[] Body,
    TimeSpan Pace = default, bool Cut = false)
{
    public static DirectConnectionPipeResponse Ok(string body, params (string Name, string Value)[] headers)
        => new(200, "OK", headers, Encoding.UTF8.GetBytes(body));

    public static DirectConnectionPipeResponse Answer(int status, string reason, params (string Name, string Value)[] headers)
        => new(status, reason, headers, []);
}

/// <summary>
/// A stand-in for the helper's gateway: a real named pipe served by this process (so <see cref="DirectConnectionGateway.ConnectAsync"/>
/// checks pass) that speaks minimal HTTP/1.1 with keep-alive. Records each request line and its headers, and answers with
/// <see cref="Respond"/>. Requests have no body (the gateway takes only GET and HEAD).
/// </summary>
internal sealed class DirectConnectionPipeHttpServer : IAsyncDisposable
{
    private readonly CancellationTokenSource _stop = new();
    private readonly ConcurrentBag<NamedPipeServerStream> _streams = [];
    private readonly ConcurrentDictionary<int, NamedPipeServerStream> _connected = new();
    private readonly Task _accept;
    private int _connections;

    public DirectConnectionPipeHttpServer()
    {
        // Not DirectEngineHost.NewPipeName, which the native regression tests cannot reach (this file is linked into them).
        PipeName = DirectEngineHost.PipeNamePrefix + Guid.NewGuid().ToString("N");
        // The first instance exists before the constructor returns, so a client never races the server.
        _accept = AcceptLoopAsync(NewInstance());
    }

    public string PipeName { get; }
    public ConcurrentQueue<DirectConnectionPipeRequest> Requests { get; } = new();
    public int Connections => Volatile.Read(ref _connections);
    public Func<DirectConnectionPipeRequest, DirectConnectionPipeResponse> Respond { get; set; } = _ => DirectConnectionPipeResponse.Ok("gateway-body");

    public DirectConnectionGateway Gateway(long generation, string token = DirectConnectionSamples.GatewayToken,
        string savedBaseUrl = DirectConnectionSamples.ServerUrl)
        => new(PipeName, token, Environment.ProcessId, generation, savedBaseUrl);

    private NamedPipeServerStream NewInstance()
    {
        var stream = new NamedPipeServerStream(PipeName, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        _streams.Add(stream);
        return stream;
    }

    private async Task AcceptLoopAsync(NamedPipeServerStream next)
    {
        while (true)
        {
            try { await next.WaitForConnectionAsync(_stop.Token).ConfigureAwait(false); }
            catch { return; }
            var id = Interlocked.Increment(ref _connections);
            var connected = next;
            _connected[id] = connected;
            _ = Task.Run(() => ServeAsync(connected, id));
            try { next = NewInstance(); }
            catch { return; }
        }
    }

    private async Task ServeAsync(NamedPipeServerStream stream, int connection)
    {
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                var head = await ReadHeadAsync(stream).ConfigureAwait(false);
                if (head == null) return;
                var lines = head.Split("\r\n");
                var parts = lines[0].Split(' ');
                var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var line in lines.Skip(1))
                {
                    var colon = line.IndexOf(':');
                    if (colon <= 0) continue;
                    var name = line[..colon];
                    var value = line[(colon + 1)..].Trim();
                    headers[name] = headers.TryGetValue(name, out var existing) ? existing + ", " + value : value;
                }
                var request = new DirectConnectionPipeRequest(parts[0], parts[1], parts[2], headers, connection);
                Requests.Enqueue(request);
                var response = Respond(request);
                var text = new StringBuilder();
                text.Append("HTTP/1.1 ").Append(response.Status).Append(' ').Append(response.Reason).Append("\r\n");
                foreach (var (name, value) in response.Headers) text.Append(name).Append(": ").Append(value).Append("\r\n");
                // A cut answer promises twice its body and then closes the pipe: a path lost in the middle of the media.
                text.Append("Content-Length: ").Append(response.Cut ? response.Body.Length * 2 : response.Body.Length).Append("\r\n\r\n");
                await stream.WriteAsync(Encoding.ASCII.GetBytes(text.ToString())).ConfigureAwait(false);
                if (request.Method != "HEAD" && response.Body.Length > 0)
                {
                    // A paced body arrives in 64,000-byte pieces, Pace apart, so a speed test has whole windows to measure.
                    var size = response.Pace > TimeSpan.Zero ? 64_000 : response.Body.Length;
                    for (var offset = 0; offset < response.Body.Length; offset += size)
                    {
                        if (offset > 0) await Task.Delay(response.Pace, _stop.Token).ConfigureAwait(false);
                        await stream.WriteAsync(response.Body.AsMemory(offset, Math.Min(size, response.Body.Length - offset))).ConfigureAwait(false);
                        await stream.FlushAsync().ConfigureAwait(false);
                    }
                }
                await stream.FlushAsync().ConfigureAwait(false);
                if (response.Cut)
                {
                    stream.WaitForPipeDrain();
                    return;
                }
            }
        }
        catch { /* The client closed the connection. */ }
        finally
        {
            _connected.TryRemove(connection, out _);
            await stream.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>Breaks every open connection, also in the middle of a body; new ones are still accepted.</summary>
    public void DropConnections()
    {
        foreach (var stream in _connected.Values) stream.Dispose();
    }

    private async Task<string?> ReadHeadAsync(Stream stream)
    {
        var bytes = new List<byte>(512);
        var one = new byte[1];
        while (true)
        {
            var read = await stream.ReadAsync(one, _stop.Token).ConfigureAwait(false);
            if (read == 0) return null;
            bytes.Add(one[0]);
            var n = bytes.Count;
            if (n >= 4 && bytes[n - 4] == '\r' && bytes[n - 3] == '\n' && bytes[n - 2] == '\r' && bytes[n - 1] == '\n')
                return Encoding.ASCII.GetString(bytes.ToArray(), 0, n - 4);
            if (n > 64 * 1024) return null;
        }
    }

    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        foreach (var stream in _streams)
        {
            try { await stream.DisposeAsync().ConfigureAwait(false); } catch { }
        }
        try { await _accept.ConfigureAwait(false); } catch { }
        _stop.Dispose();
    }
}

/// <summary>The fetcher's own handler: records what reached it, which must be everything the gateway does not carry.</summary>
internal sealed class DirectConnectionRegularHandler : HttpMessageHandler
{
    public ConcurrentQueue<(HttpMethod Method, Uri Uri)> Requests { get; } = new();
    public bool Disposed;

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Requests.Enqueue((request.Method, request.RequestUri!));
        return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
        {
            Content = new StringContent("regular-body"),
            RequestMessage = request,
        });
    }

    protected override void Dispose(bool disposing)
    {
        Disposed = true;
        base.Dispose(disposing);
    }
}
