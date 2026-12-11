using System.Text;
using SiloPlayer.Core.Services;

namespace SiloPlayer.Tests;

public sealed class LoopbackPlaybackRequestTests
{
    [Fact]
    public async Task ReadsARequestAcrossBufferBoundaries()
    {
        var linePrefix = "GET /resource?id=";
        var lineSuffix = " HTTP/1.1";
        var target = linePrefix + new string('a', LoopbackPlaybackRequest.MaxRequestLineBytes -
            linePrefix.Length - lineSuffix.Length);
        using var stream = RequestStream(target + lineSuffix + "\r\nRange: bytes=3-\r\n\r\n", chunkBytes: 31);

        var request = await LoopbackPlaybackRequest.ReadAsync(stream, CancellationToken.None);

        Assert.NotNull(request);
        Assert.Equal("GET", request.Method);
        Assert.Equal(target[4..], request.Target);
        Assert.Equal("bytes=3-", request.Headers["range"]);
    }

    [Fact]
    public async Task RejectsAnUnterminatedRequestLineAsBytesArrive()
    {
        using var stream = RequestStream(new string('a', LoopbackPlaybackRequest.MaxRequestHeaderBytes), chunkBytes: 1024);

        Assert.Null(await LoopbackPlaybackRequest.ReadAsync(stream, CancellationToken.None));
        Assert.InRange(stream.Position, LoopbackPlaybackRequest.MaxRequestLineBytes + 1,
            LoopbackPlaybackRequest.MaxRequestLineBytes + 1024);
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(1, false)]
    public async Task EnforcesTheTotalHeaderByteLimitIncludingTheTerminator(int extraBytes, bool accepted)
    {
        const string prefix = "GET /stream?k=fixture HTTP/1.1\r\nX-Large: ";
        const string suffix = "\r\n\r\n";
        var value = new string('a', LoopbackPlaybackRequest.MaxRequestHeaderBytes - prefix.Length - suffix.Length + extraBytes);
        using var stream = RequestStream(prefix + value + suffix);

        var request = await LoopbackPlaybackRequest.ReadAsync(stream, CancellationToken.None);

        Assert.Equal(accepted, request is not null);
        Assert.Equal(LoopbackPlaybackRequest.MaxRequestHeaderBytes, stream.Position);
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(1, false)]
    public async Task CountsDuplicateHeadersTowardTheHeaderCountLimit(int extraHeaders, bool accepted)
    {
        var headers = string.Concat(Enumerable.Repeat("X-Header: fixture\r\n",
            LoopbackPlaybackRequest.MaxHeaderCount + extraHeaders));
        using var stream = RequestStream("GET /stream?k=fixture HTTP/1.1\r\n" + headers + "\r\n");

        var request = await LoopbackPlaybackRequest.ReadAsync(stream, CancellationToken.None);

        Assert.Equal(accepted, request is not null);
    }

    private static ChunkedRequest RequestStream(string request, int chunkBytes = 4096) =>
        new(Encoding.ASCII.GetBytes(request), chunkBytes);

    private sealed class ChunkedRequest(byte[] bytes, int chunkBytes) : MemoryStream(bytes)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            base.ReadAsync(buffer[..Math.Min(buffer.Length, chunkBytes)], cancellationToken);
    }
}
