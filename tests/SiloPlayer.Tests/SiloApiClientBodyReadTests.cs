using System.Net;
using System.Net.Http.Headers;
using System.Text;
using SiloPlayer.Core.Api;

namespace SiloPlayer.Tests;

/// <summary>
/// The client sends every request with ResponseHeadersRead, so HttpClient's own timeout ends at
/// the headers. These cover what bounds the body after that, and what a 401 holds while it waits
/// for a token refresh.
/// </summary>
public sealed class SiloApiClientBodyReadTests
{
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(20);

    [Fact]
    public async Task ABodyThatStallsAfterItsHeadersEndsAsATimeout()
    {
        HttpResponseMessage? sent = null;
        var client = CreateClient(TimeSpan.FromMilliseconds(250), (_, _) => sent = Stalled(HttpStatusCode.OK));

        var error = await Assert.ThrowsAsync<TaskCanceledException>(
            () => client.GetAsync<TestDto>("/api/v2/test").WaitAsync(Guard));

        // The same shape HttpClient uses for its own timeout, so callers tell it from a cancel.
        Assert.IsType<TimeoutException>(error.InnerException);
        Assert.True(((TrackingResponse)sent!).IsDisposed);
    }

    [Fact]
    public async Task AStalledErrorBodyOfARequestWithoutContentEndsAsATimeout()
    {
        var client = CreateClient(TimeSpan.FromMilliseconds(250), (_, _) => Stalled(HttpStatusCode.InternalServerError));

        var error = await Assert.ThrowsAsync<TaskCanceledException>(
            () => client.PostNoContentAsync("/api/v2/test", new Dictionary<string, object?> { ["a"] = 1 }).WaitAsync(Guard));

        Assert.IsType<TimeoutException>(error.InnerException);
    }

    [Theory]
    [InlineData(HttpStatusCode.OK)]
    [InlineData(HttpStatusCode.InternalServerError)]
    public async Task GetWithETagBoundsBothSuccessAndErrorBodies(HttpStatusCode status)
    {
        var client = CreateClient(TimeSpan.FromMilliseconds(250), (_, _) => Stalled(status));

        var error = await Assert.ThrowsAsync<TaskCanceledException>(() =>
            client.GetWithETagAsync<TestDto>(client.CaptureContext(), "/api/v2/test").WaitAsync(Guard));

        Assert.IsType<TimeoutException>(error.InnerException);
    }

    [Fact]
    public async Task TheCallersOwnCancelDuringTheBodyStaysACancel()
    {
        var reading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var client = CreateClient(TimeSpan.FromSeconds(30), (_, _) => Stalled(HttpStatusCode.OK, reading));
        using var caller = new CancellationTokenSource();

        var read = client.GetAsync<TestDto>("/api/v2/test", caller.Token);
        await reading.Task.WaitAsync(Guard);
        caller.Cancel();

        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => read.WaitAsync(Guard));
        Assert.IsNotType<TimeoutException>(error.InnerException);
    }

    [Fact]
    public async Task ABodyThatArrivesInTimeIsReadAsBefore()
    {
        var client = CreateClient(TimeSpan.FromSeconds(30), (_, _) => Json(HttpStatusCode.OK, """{"name":"ok"}"""));

        Assert.Equal("ok", (await client.GetAsync<TestDto>("/api/v2/test")).Name);
    }

    [Fact]
    public async Task AnUnauthorizedBodyIsReadBeforeTheRefreshStarts()
    {
        MemoryStream? unauthorizedBody = null;
        var client = CreateClient(TimeSpan.FromSeconds(30), (request, _) =>
        {
            if (request.Headers.Authorization?.Parameter == "new-token") return Json(HttpStatusCode.OK, """{"name":"ok"}""");
            unauthorizedBody = new MemoryStream(Encoding.UTF8.GetBytes("""{"error":"unauthorized","message":"expired"}"""));
            return Streamed(HttpStatusCode.Unauthorized, unauthorizedBody);
        });
        client.SetAccessToken("old-token");
        long? positionAtRefresh = null, lengthAtRefresh = null;
        client.SetTokenRefresher(_ =>
        {
            // An unread body keeps its HTTP/1.1 connection out of the pool the refresh needs.
            positionAtRefresh = unauthorizedBody!.Position;
            lengthAtRefresh = unauthorizedBody.Length;
            client.SetAccessToken("new-token");
            return Task.FromResult(true);
        });

        var result = await client.GetAsync<TestDto>("/api/v2/test").WaitAsync(Guard);

        Assert.Equal("ok", result.Name);
        Assert.True(lengthAtRefresh > 0);
        Assert.Equal(lengthAtRefresh, positionAtRefresh);
    }

    [Fact]
    public async Task AnUnauthorizedProblemIsStillReportedWhenTheRefreshIsRefused()
    {
        var client = CreateClient(TimeSpan.FromSeconds(30), (_, _) => Streamed(HttpStatusCode.Unauthorized,
            new MemoryStream(Encoding.UTF8.GetBytes("""{"error":"unauthorized","message":"expired"}"""))));
        client.SetAccessToken("old-token");
        client.SetTokenRefresher(_ => Task.FromResult(false));

        var error = await Assert.ThrowsAsync<ApiException>(() => client.GetAsync<TestDto>("/api/v2/test").WaitAsync(Guard));

        Assert.Equal(401, error.StatusCode);
        Assert.Equal("unauthorized", error.ErrorCode);
        Assert.Equal("expired", error.Message);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnUnreadableUnauthorizedBodyDoesNotPreventRefresh(bool stall)
    {
        HttpContent body = stall ? new StreamContent(new StalledStream(null)) : new FailingContent();
        var client = CreateClient(TimeSpan.FromMilliseconds(250), (request, _) =>
            request.Headers.Authorization?.Parameter == "new-token"
                ? Json(HttpStatusCode.OK, """{"name":"ok"}""")
                : new TrackingResponse(HttpStatusCode.Unauthorized) { Content = body });
        client.SetAccessToken("old-token");
        client.SetTokenRefresher(_ =>
        {
            Assert.Throws<ObjectDisposedException>(() => body.ReadAsStream());
            client.SetAccessToken("new-token");
            return Task.FromResult(true);
        });

        var result = await client.GetAsync<TestDto>("/api/v2/test").WaitAsync(Guard);

        Assert.Equal("ok", result.Name);
    }

    [Fact]
    public async Task AnOversizedUnauthorizedBodyIsDiscardedButItsStatusStillSurfaces()
    {
        using var oversized = new MemoryStream(new byte[64 * 1024 + 1]);
        var client = CreateClient(TimeSpan.FromSeconds(30), (_, _) => Streamed(HttpStatusCode.Unauthorized, oversized));
        client.SetAccessToken("old-token");
        client.SetTokenRefresher(_ =>
        {
            Assert.False(oversized.CanRead);
            return Task.FromResult(false);
        });

        var error = await Assert.ThrowsAsync<ApiException>(() => client.GetAsync<TestDto>("/api/v2/test").WaitAsync(Guard));

        Assert.Equal(401, error.StatusCode);
    }

    [Fact]
    public async Task ADownloadThatKeepsArrivingIsNotCutOffAtTheRequestTimeout()
    {
        // A book on a slow connection: the whole body takes longer than the request timeout, but
        // no single wait for the next piece does. Ten pieces 150 ms apart against a 1 s timeout.
        var expected = Enumerable.Range(0, 10 * 4096).Select(index => (byte)index).ToArray();
        var client = CreateClient(TimeSpan.FromSeconds(1), (_, _) =>
            Streamed(HttpStatusCode.OK, new SlowStream(expected, 4096, TimeSpan.FromMilliseconds(150))));
        var elapsed = System.Diagnostics.Stopwatch.StartNew();

        var bytes = await client.SendRawBytesRequestAsync(client.CaptureContext(), HttpMethod.Get, "/api/v2/ebooks/book/files/1/read")
            .WaitAsync(Guard);

        Assert.True(elapsed.Elapsed > TimeSpan.FromSeconds(1), "The download did not outlast the request timeout, so this proved nothing.");
        Assert.Equal(expected, bytes);
    }

    [Fact]
    public async Task ADownloadThatStopsArrivingEndsAsATimeout()
    {
        var client = CreateClient(TimeSpan.FromMilliseconds(250), (_, _) => Stalled(HttpStatusCode.OK));

        var error = await Assert.ThrowsAsync<TaskCanceledException>(() =>
            client.SendRawBytesRequestAsync(client.CaptureContext(), HttpMethod.Get, "/api/v2/ebooks/book/files/1/read").WaitAsync(Guard));

        Assert.IsType<TimeoutException>(error.InnerException);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ADownloadIsReturnedWholeWithOrWithoutAStatedLength(bool statedLength)
    {
        // Larger than the first buffer, so both cases have to grow.
        var expected = Enumerable.Range(0, 300_000).Select(index => (byte)(index * 7)).ToArray();
        var stream = new SlowStream(expected, 50_000, TimeSpan.Zero);
        var client = CreateClient(TimeSpan.FromSeconds(30), (_, _) =>
        {
            var response = Streamed(HttpStatusCode.OK, stream);
            if (statedLength) response.Content!.Headers.ContentLength = expected.Length;
            return response;
        });

        var bytes = await client.SendRawBytesRequestAsync(client.CaptureContext(), HttpMethod.Get, "/api/v2/ebooks/book/files/1/read")
            .WaitAsync(Guard);

        Assert.Equal(expected, bytes);
        Assert.InRange(stream.FirstReadBufferLength, 1, 81920);
    }

    [Fact]
    public async Task ADownloadWhoseStatedLengthExceedsTheClientLimitIsRejectedBeforeReading()
    {
        var reading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var client = CreateClient(TimeSpan.FromMilliseconds(250), (_, _) =>
        {
            var response = Stalled(HttpStatusCode.OK, reading);
            response.Content.Headers.ContentLength = 512L * 1024 * 1024 + 1;
            return response;
        });

        await Assert.ThrowsAsync<HttpRequestException>(() =>
            client.SendRawBytesRequestAsync(client.CaptureContext(), HttpMethod.Get, "/api/v2/ebooks/book/files/1/read").WaitAsync(Guard));

        Assert.False(reading.Task.IsCompleted);
    }

    [Fact]
    public async Task AFailedDownloadStillReportsTheServersProblem()
    {
        var client = CreateClient(TimeSpan.FromSeconds(30), (_, _) =>
            Json(HttpStatusCode.NotFound, """{"error":"not_found","message":"No such file"}"""));

        var error = await Assert.ThrowsAsync<ApiException>(() =>
            client.SendRawBytesRequestAsync(client.CaptureContext(), HttpMethod.Get, "/api/v2/ebooks/book/files/1/read").WaitAsync(Guard));

        Assert.Equal(404, error.StatusCode);
        Assert.Equal("No such file", error.Message);
    }

    [Fact]
    public async Task RequestsQueuedBehindARefusedRefreshShareItsAnswer()
    {
        const int callers = 6;
        var bodiesRead = 0;
        var everyoneQueued = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var refreshCount = 0;
        var client = CreateClient(TimeSpan.FromSeconds(30), (_, _) => Streamed(HttpStatusCode.Unauthorized,
            new SignalAtEndStream(Encoding.UTF8.GetBytes("""{"error":"unauthorized","message":"expired"}"""), () =>
            {
                if (Interlocked.Increment(ref bodiesRead) == callers) everyoneQueued.TrySetResult();
            })));
        client.SetAccessToken("old-token");
        client.SetTokenRefresher(async _ =>
        {
            Interlocked.Increment(ref refreshCount);
            // Every caller has its 401 and has read the body, so all of them are waiting on this refresh.
            await everyoneQueued.Task;
            return false;
        });

        var calls = Enumerable.Range(0, callers)
            .Select(_ => Assert.ThrowsAsync<ApiException>(() => client.GetAsync<TestDto>("/api/v2/test")))
            .ToArray();
        var errors = await Task.WhenAll(calls).WaitAsync(Guard);

        Assert.All(errors, error => Assert.Equal(401, error.StatusCode));
        // One refusal answers the whole queue; each caller used to ask the server again in turn.
        Assert.Equal(1, refreshCount);
    }

    [Fact]
    public async Task ARequestThatArrivesAfterARefusedRefreshAsksAgain()
    {
        var refreshCount = 0;
        var client = CreateClient(TimeSpan.FromSeconds(30), (request, _) =>
            request.Headers.Authorization?.Parameter == "new-token"
                ? Json(HttpStatusCode.OK, """{"name":"ok"}""")
                : Json(HttpStatusCode.Unauthorized, """{"error":"unauthorized","message":"expired"}"""));
        client.SetAccessToken("old-token");
        client.SetTokenRefresher(_ =>
        {
            if (Interlocked.Increment(ref refreshCount) == 1) return Task.FromResult(false);
            client.SetAccessToken("new-token");
            return Task.FromResult(true);
        });

        await Assert.ThrowsAsync<ApiException>(() => client.GetAsync<TestDto>("/api/v2/test").WaitAsync(Guard));
        // The earlier refusal is not remembered: the server may be back, so this request tries.
        var result = await client.GetAsync<TestDto>("/api/v2/test").WaitAsync(Guard);

        Assert.Equal("ok", result.Name);
        Assert.Equal(2, refreshCount);
    }

    private static SiloApiClient CreateClient(TimeSpan timeout, Func<HttpRequestMessage, CancellationToken, HttpResponseMessage> respond)
    {
        var client = new SiloApiClient(new HttpClient(new DelegateHandler(respond)) { Timeout = timeout });
        client.SetBaseUrl("https://example.test");
        return client;
    }

    private static TrackingResponse Json(HttpStatusCode status, string json) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static TrackingResponse Streamed(HttpStatusCode status, Stream body)
    {
        var content = new StreamContent(body);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };
        return new(status) { Content = content };
    }

    private static TrackingResponse Stalled(HttpStatusCode status, TaskCompletionSource? reading = null) =>
        Streamed(status, new StalledStream(reading));

    private sealed class TestDto
    {
        public string Name { get; set; } = "";
    }

    private sealed class DelegateHandler(Func<HttpRequestMessage, CancellationToken, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(respond(request, cancellationToken));
    }

    private sealed class TrackingResponse(HttpStatusCode status) : HttpResponseMessage(status)
    {
        public bool IsDisposed { get; private set; }

        protected override void Dispose(bool disposing)
        {
            IsDisposed = true;
            base.Dispose(disposing);
        }
    }

    private sealed class FailingContent : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context)
            => Task.FromException(new IOException("Connection reset during body read."));

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }

    /// <summary>A body that arrives a piece at a time with a pause before each piece.</summary>
    private sealed class SlowStream(byte[] bytes, int pieceSize, TimeSpan pause) : Stream
    {
        private int _position;
        public int FirstReadBufferLength { get; private set; }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_position == bytes.Length) return 0;
            if (_position == 0) FirstReadBufferLength = buffer.Length;
            if (pause > TimeSpan.Zero) await Task.Delay(pause, cancellationToken);
            var count = Math.Min(Math.Min(pieceSize, buffer.Length), bytes.Length - _position);
            bytes.AsMemory(_position, count).CopyTo(buffer);
            _position += count;
            return count;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override int Read(byte[] buffer, int offset, int count)
            => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    /// <summary>A body that reports when the client has read it to the end.</summary>
    private sealed class SignalAtEndStream(byte[] bytes, Action atEnd) : Stream
    {
        private readonly MemoryStream _inner = new(bytes);
        private int _signalled;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count)
        {
            var read = _inner.Read(buffer, offset, count);
            if (read == 0 && Interlocked.Exchange(ref _signalled, 1) == 0) atEnd();
            return read;
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var read = _inner.Read(buffer.Span);
            if (read == 0 && Interlocked.Exchange(ref _signalled, 1) == 0) atEnd();
            return ValueTask.FromResult(read);
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => Task.FromResult(Read(buffer, offset, count));

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    /// <summary>Headers have arrived; the body never does. Only cancellation ends a read.</summary>
    private sealed class StalledStream(TaskCompletionSource? reading) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            reading?.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return 0;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException("The client reads bodies asynchronously.");
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
