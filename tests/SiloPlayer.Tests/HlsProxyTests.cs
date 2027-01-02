using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using SiloPlayer.Core.Services;
using SiloPlayer.Services;

namespace SiloPlayer.Tests;

public sealed class HlsProxyTests
{
    [Theory]
    [InlineData("2", true, true)]
    [InlineData(null, true, false)]
    [InlineData("3", true, false)]
    [InlineData("-1", true, false)]
    [InlineData("2, 1", true, false)]
    [InlineData("2", false, false)]
    public async Task PastEndProofRequiresPlaybackToReachTheLastDeliveredSegment(
        string? lastSegmentHeader, bool vod, bool confirmed)
    {
        var handler = new RecordingHandler(uri =>
        {
            if (uri.AbsolutePath.EndsWith(".m3u8", StringComparison.Ordinal))
                return Playlist("#EXTM3U\n#EXT-X-MEDIA-SEQUENCE:0\n" +
                    (vod ? "#EXT-X-PLAYLIST-TYPE:VOD\n" : "") +
                    "#EXTINF:2.5,\nseg_00000.m4s\n#EXTINF:3.125,\nseg_00001.m4s\n" +
                    "#EXTINF:3.125,\nseg_00002.m4s\n#EXTINF:3,\nseg_00003.m4s\n#EXT-X-ENDLIST\n");
            var response = Media();
            response.Content.Headers.ContentLength = null; // Exercise unknown-length framing through socket close.
            if (uri.AbsolutePath.EndsWith("seg_00003.m4s", StringComparison.Ordinal) && lastSegmentHeader != null)
                response.Headers.TryAddWithoutValidation("X-Silo-Last-Segment", lastSegmentHeader);
            return response;
        });
        using var proxy = new HlsProxy("https://server.test/master.m3u8", null, () => null, handler);
        using var player = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
        var manifestUrl = proxy.Start();
        var playlist = await player.GetStringAsync(manifestUrl);
        var routes = Routes(manifestUrl, playlist);

        await ReadSegmentThroughCloseAsync(routes[3], vod); // A read ahead can see the empty tail first.
        Assert.False(proxy.HasConfirmedEndAt(manifestUrl, 5.625));
        await ReadSegmentThroughCloseAsync(routes[2], vod);
        Assert.False(proxy.HasConfirmedEndAt(manifestUrl, 5.624));
        Assert.Equal(confirmed, proxy.HasConfirmedEndAt(manifestUrl, 5.625));
        Assert.False(proxy.HasConfirmedEndAt(manifestUrl + "-old", 8));
        proxy.Stop();
        Assert.False(proxy.HasConfirmedEndAt(manifestUrl, 8));
    }

    private static async Task ReadSegmentThroughCloseAsync(Uri route, bool chunked)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var client = new TcpClient();
        await client.ConnectAsync(route.Host, route.Port, timeout.Token);
        await using var stream = client.GetStream();
        await stream.WriteAsync(Encoding.ASCII.GetBytes(
            $"GET {route.PathAndQuery} HTTP/1.1\r\nHost: {route.Authority}\r\nConnection: close\r\n\r\n"), timeout.Token);
        using var reader = new StreamReader(stream);
        Assert.EndsWith(chunked ? "\r\n\r\n00000005\r\nmedia\r\n0\r\n\r\n" : "\r\n\r\nmedia", await reader.ReadToEndAsync(timeout.Token));
    }

    private const string Vod = "#EXTM3U\n#EXT-X-PLAYLIST-TYPE:VOD\n#EXTINF:5,\nfirst.ts\n#EXTINF:5,\nlast.ts\n";
    private const string Tail = "#EXTINF:5,\ntail.ts\n#EXT-X-ENDLIST\n";

    private static Uri[] Routes(string root, string playlist) => playlist
        .Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
        .Where(line => !line.StartsWith('#')).Select(line => new Uri(new Uri(root), line)).ToArray();

    private static HttpResponseMessage EmptyTail()
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([]) };
        response.Headers.Add("X-Silo-Last-Segment", "1");
        return response;
    }

    [Fact]
    public async Task EmptyUnmarkedMediaDoesNotCountButAnEmptyMarkerDoes()
    {
        var attempts = 0;
        var handler = new RecordingHandler(uri => uri.AbsolutePath switch
        {
            "/master.m3u8" => Playlist(Vod + Tail),
            "/tail.ts" => EmptyTail(),
            _ => ++attempts == 1 ? new(HttpStatusCode.OK) { Content = new ByteArrayContent([]) } : Media()
        });
        using var proxy = new HlsProxy("https://server.test/master.m3u8", null, () => null, handler);
        using var player = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
        var root = proxy.Start();
        var routes = Routes(root, await player.GetStringAsync(root));
        Assert.Empty(await player.GetByteArrayAsync(routes[1]));
        Assert.Empty(await player.GetByteArrayAsync(routes[2]));
        Assert.False(proxy.HasConfirmedEndAt(root, 5));
        Assert.Equal("media", await player.GetStringAsync(routes[1]));
        Assert.True(proxy.HasConfirmedEndAt(root, 5));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task HttpCompletionWaitsForAccountingEvenAfterTheEntireBodyArrives(bool delayMarker, bool knownLength)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var ct = timeout.Token;
        var delayed = new HeldEofStream(delayMarker ? [] : "media"u8.ToArray());
        var handler = new RecordingHandler(uri =>
        {
            if (uri.AbsolutePath == "/master.m3u8") return Playlist(Vod + Tail);
            var marker = uri.AbsolutePath == "/tail.ts";
            var response = marker ? EmptyTail() : Media();
            if (marker == delayMarker)
            {
                response.Content = new StreamContent(delayed);
                if (!knownLength) response.Content.Headers.ContentLength = null;
            }
            return response;
        });
        using var proxy = new HlsProxy("https://server.test/master.m3u8", null, () => null, handler);
        using var player = new HttpClient();
        var root = proxy.Start();
        var routes = Routes(root, await player.GetStringAsync(root, ct));
        await player.GetByteArrayAsync(routes[delayMarker ? 1 : 2], ct);
        var headers = player.GetAsync(routes[delayMarker ? 2 : 1], HttpCompletionOption.ResponseHeadersRead, ct);
        await delayed.Waiting.Task.WaitAsync(ct);
        if (knownLength && delayMarker)
        {
            try
            {
                Assert.False(headers.IsCompleted);
                Assert.False(proxy.HasConfirmedEndAt(root, 5));
            }
            finally { delayed.Release.TrySetResult(); }
            using var empty = await headers;
            Assert.Equal(0L, empty.Content.Headers.ContentLength);
            Assert.True(proxy.HasConfirmedEndAt(root, 5));
            return;
        }
        using var response = await headers;
        using var body = await response.Content.ReadAsStreamAsync(ct);
        if (!delayMarker) await body.ReadExactlyAsync(new byte[knownLength ? 4 : 5], ct);
        var last = new byte[1];
        var completion = body.ReadAsync(last, ct);
        try
        {
            if (knownLength) Assert.Equal(5L, response.Content.Headers.ContentLength);
            else Assert.True(response.Headers.TransferEncodingChunked);
            Assert.False(completion.IsCompleted);
            Assert.False(proxy.HasConfirmedEndAt(root, 5));
        }
        finally { delayed.Release.TrySetResult(); }
        Assert.Equal(knownLength ? 1 : 0, await completion);
        if (knownLength) Assert.Equal((byte)'a', last[0]);
        Assert.True(proxy.HasConfirmedEndAt(root, 5));
    }

    [Theory]
    [InlineData(1, 5, 10, true)]
    [InlineData(1, 4, 10, true)]  // Overlap.
    [InlineData(1, 6, 10, false)] // Gap.
    [InlineData(1, 5, 11, false)] // Different total.
    [InlineData(0, 5, 10, false)] // Prefix belongs to another segment.
    public async Task TruncatedVodRetainsResumeLengthAndRequiresContiguousDelivery(
        int interruptedSegment, int start, int total, bool confirmed)
    {
        var attempts = 0;
        var handler = new RecordingHandler(uri =>
        {
            if (uri.AbsolutePath == "/master.m3u8") return Playlist(Vod + Tail);
            if (uri.AbsolutePath == "/tail.ts") return EmptyTail();
            if (++attempts > 1)
            {
                var resumed = new HttpResponseMessage(HttpStatusCode.PartialContent)
                {
                    Content = new ByteArrayContent(new byte[total - start])
                };
                resumed.Content.Headers.ContentRange = new ContentRangeHeaderValue(start, total - 1, total);
                return resumed;
            }
            var response = Media();
            response.Content.Headers.ContentLength = 10;
            return response;
        });
        using var proxy = new HlsProxy("https://server.test/master.m3u8", null, () => null, handler);
        using var player = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
        var root = proxy.Start();
        var routes = Routes(root, await player.GetStringAsync(root));
        await player.GetByteArrayAsync(routes[2]);
        using var response = await player.GetAsync(routes[interruptedSegment], HttpCompletionOption.ResponseHeadersRead);
        Assert.Equal(10L, response.Content.Headers.ContentLength);
        await Assert.ThrowsAsync<HttpRequestException>(() => response.Content.ReadAsByteArrayAsync());
        Assert.False(proxy.HasConfirmedEndAt(root, 5));

        using var request = new HttpRequestMessage(HttpMethod.Get, routes[1]);
        request.Headers.Range = new RangeHeaderValue(start, null);
        using var resume = await player.SendAsync(request);
        Assert.Equal(HttpStatusCode.PartialContent, resume.StatusCode);
        Assert.Equal($"bytes={start}-", handler.Requests[^1].Headers.Range?.ToString());
        Assert.Equal(total - start, (await resume.Content.ReadAsByteArrayAsync()).Length);
        Assert.Equal(confirmed, proxy.HasConfirmedEndAt(root, 5));
    }

    private sealed class HeldEofStream(byte[] bytes) : MemoryStream(bytes)
    {
        public TaskCompletionSource Waiting { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var count = await base.ReadAsync(buffer, cancellationToken);
            if (count == 0)
            {
                Waiting.TrySetResult();
                await Release.Task.WaitAsync(cancellationToken);
            }
            return count;
        }
    }

    [Fact]
    public async Task CompletedPlaylistOwnsReusedUrlsAndCountsEntriesBeforeTheVodTag()
    {
        const string prefix = "#EXTM3U\n#EXTINF:7,\nfirst.ts\n#EXT-X-PLAYLIST-TYPE:VOD\n#EXTINF:5,\nlast.ts\n";
        var reads = 0;
        var handler = new RecordingHandler(uri => uri.AbsolutePath switch
        {
            "/master.m3u8" => Playlist(++reads == 1 ? prefix : prefix + Tail),
            "/tail.ts" => EmptyTail(),
            _ => Media()
        });
        using var proxy = new HlsProxy("https://server.test/master.m3u8", null, () => null, handler);
        using var player = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
        var root = proxy.Start();
        var old = Routes(root, await player.GetStringAsync(root));
        var current = Routes(root, await player.GetStringAsync(root));
        Assert.NotEqual(old[1], current[1]);
        Assert.Empty(await player.GetByteArrayAsync(current[2]));
        Assert.Equal("media", await player.GetStringAsync(old[1]));
        Assert.False(proxy.HasConfirmedEndAt(root, 7));
        Assert.Equal("media", await player.GetStringAsync(current[1]));
        Assert.False(proxy.HasConfirmedEndAt(root, 6.999));
        Assert.True(proxy.HasConfirmedEndAt(root, 7));
        Assert.Equal(current, Routes(root, await player.GetStringAsync(root)));
        Assert.True(proxy.HasConfirmedEndAt(root, 7));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OnlyTheSolePrimaryVariantCanConfirmPlayback(bool multipleVariants)
    {
        var handler = new RecordingHandler(uri => uri.AbsolutePath switch
        {
            "/master.m3u8" => Playlist("#EXTM3U\n#EXT-X-MEDIA:TYPE=AUDIO,GROUP-ID=\"a\",URI=\"audio.m3u8\"\n" +
                "#EXT-X-STREAM-INF:BANDWIDTH=100,AUDIO=\"a\"\nvideo.m3u8\n" +
                (multipleVariants ? "#EXT-X-STREAM-INF:BANDWIDTH=200\nother.m3u8\n" : "")),
            "/audio.m3u8" => Playlist(Vod + Tail),
            "/video.m3u8" => Playlist(Vod.Replace("#EXTINF:5,", "#EXTINF:10,") + Tail),
            "/other.m3u8" => Playlist(Vod.Replace("#EXTINF:5,", "#EXTINF:15,") + Tail),
            "/tail.ts" => EmptyTail(),
            _ => Media()
        });
        using var proxy = new HlsProxy("https://server.test/master.m3u8", null, () => null, handler);
        using var player = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
        var root = proxy.Start();
        var master = await player.GetStringAsync(root);
        var variants = Routes(root, master);
        var audio = Routes(root, await player.GetStringAsync(new Uri(new Uri(root), master.Split('"')[3])));
        var video = Routes(root, await player.GetStringAsync(variants[0]));
        Assert.Equal("media", await player.GetStringAsync(audio[1]));
        Assert.Empty(await player.GetByteArrayAsync(audio[2]));
        Assert.False(proxy.HasConfirmedEndAt(root, 6));
        Assert.Empty(await player.GetByteArrayAsync(video[2]));
        Assert.False(proxy.HasConfirmedEndAt(root, 10));
        Assert.Equal("media", await player.GetStringAsync(video[1]));
        if (multipleVariants) await player.GetStringAsync(variants[1]);
        Assert.Equal(!multipleVariants, proxy.HasConfirmedEndAt(root, 10));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BufferedRetryInvalidatesCleanTimeAndSegmentsOnlyForMedia(bool subtitle)
    {
        static long Stamp(long ms) => ms * System.Diagnostics.Stopwatch.Frequency / 1_000;
        var now = 0L;
        BufferingQualityController? controller = null;
        var meter = new MediaRecoveryMeter { OnMediaTrouble = _ => controller!.ReportRecoveryMediaTrouble(now) };
        controller = new("always", () => meter.ResetRecovery(Stamp(now)));
        controller.Adopt(new("plan", "adoption", "auto", "1080p", 8_000, []), 0);
        controller.SetRecoveryPlaying(0);
        for (var i = 0; i < 8; i++)
        {
            using var segment = meter.BeginResponse(isSegment: true);
            segment.Read(100_000, Stamp(i * 100));
            segment.Read(400_000, Stamp(i * 100 + 20));
            segment.Complete();
        }
        now = 125_000;
        Assert.NotNull(meter.HeadroomKbps(now));
        var attempts = 0;
        var handler = new RecordingHandler(uri => uri.AbsolutePath.EndsWith(".m3u8")
            ? Playlist("#EXTM3U\n#EXT-X-MEDIA:TYPE=SUBTITLES,URI=\"sub.vtt\"\n#EXTINF:4,\nsegment.m4s\n")
            : ++attempts == 1 ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) : Media());
        using var proxy = new HlsProxy("https://server.test/master.m3u8", null, () => null, handler) { RecoveryMeter = meter };
        using var player = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        var root = new Uri(proxy.Start());
        var playlist = await player.GetStringAsync(root);
        var route = subtitle ? playlist.Split('"')[1] : ResourceLine(playlist);
        Assert.Equal("media", await player.GetStringAsync(new Uri(root, route)));
        Assert.Equal(2, attempts);
        Assert.Equal(subtitle ? 135_000 : 10_000, controller.Stop(135_000).CleanPlayedMs);
        Assert.Equal(subtitle, meter.HeadroomKbps(135_000).HasValue);
    }

    [Fact]
    public async Task IntegratedHlsUsesTheCurrentBearerForPlaylistsAndMedia()
    {
        const string session = "/api/v2/playback/transcode/session";
        var handler = new RecordingHandler(uri => uri.AbsolutePath switch
        {
            session + "/master.m3u8" when !uri.Query.Contains("silo_rendition=") =>
                Playlist("#EXTM3U\n#EXT-X-STREAM-INF:BANDWIDTH=200\nmaster.m3u8?silo_rendition=video&token=stale&st=reference\n"),
            session + "/master.m3u8" =>
                Playlist("#EXTM3U\n#EXT-X-MAP:URI=\"segment/init.mp4?st=reference\"\n" +
                    session + "/segment/seg_00001.m4s?%74oken=stale&st=reference\n"),
            _ => Media()
        });
        var token = "first-token";
        using var proxy = new HlsProxy("https://server.test" + session + "/master.m3u8?token=stale&st=reference",
            new Uri("https://server.test"), () => token, handler);
        using var player = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
        var root = new Uri(proxy.Start());

        var master = await player.GetStringAsync(root);
        token = "rotated-token";
        var variant = await player.GetStringAsync(new Uri(root, ResourceLine(master)));
        var init = variant.Split('"')[1];
        Assert.Equal("media", await player.GetStringAsync(new Uri(root, init)));
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(root, ResourceLine(variant)));
        request.Headers.Range = new RangeHeaderValue(0, 4);
        using var response = await player.SendAsync(request);
        Assert.Equal("media", await response.Content.ReadAsStringAsync());

        Assert.Equal(4, handler.Requests.Count);
        Assert.Equal("first-token", handler.Requests[0].Headers.Authorization?.Parameter);
        Assert.Contains("silo_v=", handler.Requests[0].RequestUri!.Query);
        Assert.All(handler.Requests.Skip(1), sent => Assert.Equal("rotated-token", sent.Headers.Authorization?.Parameter));
        Assert.All(handler.Requests, sent =>
        {
            Assert.Equal("Bearer", sent.Headers.Authorization?.Scheme);
            Assert.Equal(InstalledClientVersion.Current, sent.Headers.TryGetValues("X-Silo-Client-Version", out var values) ? values.Single() : null);
            Assert.Contains("st=reference", sent.RequestUri!.Query);
            Assert.DoesNotContain("token=", sent.RequestUri.Query);
        });
        Assert.Equal("bytes=0-4", handler.Requests[^1].Headers.Range?.ToString());
        Assert.DoesNotContain("reference", master + variant);
        Assert.DoesNotContain("stale", master + variant);
    }

    [Theory]
    [InlineData("https://node.test/stream/transcode/node-signature/master.m3u8", false)]
    [InlineData("https://server.test/stream/transcode/node-signature/master.m3u8", false)]
    [InlineData("https://cdn.test/master.m3u8", false)]
    [InlineData("https://server.test/api/v2/playback/transcode/session/master.m3u8", true)]
    public async Task RedirectedPlaylistKeepsNodeAndCdnCredentialsInsideTheProxy(string manifest, bool rootUsesBearer)
    {
        var handler = new RecordingHandler(uri => uri.Host switch
        {
            "edge.test" => uri.AbsolutePath.EndsWith(".m3u8", StringComparison.Ordinal)
                ? Playlist("#EXTM3U\nsegment.m4s?signature=edge-signature&token=stale\n")
                : Media(),
            _ => new HttpResponseMessage(HttpStatusCode.Found)
            {
                Headers = { Location = new Uri("https://edge.test/path/master.m3u8?token=stale&signature=a%2Fb") }
            }
        });
        using var proxy = new HlsProxy(manifest + "?token=stale", new Uri("https://server.test"),
            () => "account-token", handler);
        using var player = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
        var root = new Uri(proxy.Start());

        var playlist = await player.GetStringAsync(root);
        var resource = ResourceLine(playlist);
        Assert.Equal("media", await player.GetStringAsync(new Uri(root, resource)));

        Assert.StartsWith("/resource?", resource);
        Assert.DoesNotContain("signature", playlist);
        Assert.DoesNotContain("edge.test", playlist);
        Assert.Collection(handler.Requests,
            first => Assert.Equal(rootUsesBearer ? "account-token" : null, first.Headers.Authorization?.Parameter),
            redirected =>
            {
                Assert.Null(redirected.Headers.Authorization);
                Assert.False(redirected.Headers.Contains("X-Silo-Client-Version"));
                Assert.Equal("?signature=a%2Fb", redirected.RequestUri?.Query);
            },
            segment =>
            {
                Assert.Null(segment.Headers.Authorization);
                Assert.False(segment.Headers.Contains("X-Silo-Client-Version"));
                Assert.Equal("https://edge.test/path/segment.m4s?signature=edge-signature", segment.RequestUri?.AbsoluteUri);
            });
        Assert.All(handler.Requests, sent => Assert.DoesNotContain("token=", sent.RequestUri!.Query));
    }

    [Fact]
    public async Task SignedNodePlaylistKeepsThePathSignatureForTheSegmentRequest()
    {
        const string path = "/stream/transcode/node-signature/";
        var handler = new RecordingHandler(uri => uri.AbsolutePath.EndsWith(".m3u8", StringComparison.Ordinal)
            ? Playlist("#EXTM3U\nsegment/seg_00001.m4s?silo_transport=marker\n") : Media());
        using var proxy = new HlsProxy("https://server.test" + path + "master.m3u8", new Uri("https://server.test"),
            () => "account-token", handler);
        using var player = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
        var root = new Uri(proxy.Start());

        var playlist = await player.GetStringAsync(root);
        Assert.DoesNotContain("node-signature", playlist);
        Assert.Equal("media", await player.GetStringAsync(new Uri(root, ResourceLine(playlist))));

        Assert.Equal(2, handler.Requests.Count);
        Assert.All(handler.Requests, sent => Assert.Null(sent.Headers.Authorization));
        Assert.Equal(path + "segment/seg_00001.m4s", handler.Requests[1].RequestUri?.AbsolutePath);
        Assert.Equal("?silo_transport=marker", handler.Requests[1].RequestUri?.Query);
    }

    [Fact]
    public async Task AnAddressThatIsNotHttpStaysAsThePlaylistWroteIt()
    {
        const string key = "#EXT-X-KEY:METHOD=AES-128,URI=\"data:text/plain;base64,AAAA\"";
        var handler = new RecordingHandler(_ => Playlist("#EXTM3U\n" + key + "\nsegment.ts\n"));
        using var proxy = new HlsProxy("https://server.test/master.m3u8", new Uri("https://server.test"),
            () => "account-token", handler);
        using var player = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };

        var playlist = await player.GetStringAsync(proxy.Start());

        Assert.Contains(key, playlist);
        Assert.StartsWith("/resource?k=", ResourceLine(playlist));
    }

    [Fact]
    public async Task OversizedPlaylistFailsOnceAndTheProxyStillServesRequests()
    {
        var attempts = 0;
        var handler = new RecordingHandler(_ =>
        {
            var response = Playlist("#EXTM3U\n");
            if (++attempts == 1)
                response.Content.Headers.ContentLength = HlsProxy.MaxPlaylistBytes + 1;
            return response;
        });
        using var proxy = new HlsProxy("https://server.test/master.m3u8", null, () => null, handler);
        using var player = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
        var root = proxy.Start();

        using var failure = await player.GetAsync(root);
        Assert.Equal(HttpStatusCode.BadGateway, failure.StatusCode);
        Assert.Single(handler.Requests);
        Assert.StartsWith("#EXTM3U", await player.GetStringAsync(root));
    }

    [Theory]
    [InlineData(7, false)]
    [InlineData(8, true)]
    public async Task PlaylistByteLimitAppliesWithoutAContentLength(int limit, bool accepted)
    {
        using var content = new ChunkedPlaylist();
        Assert.Null(content.Headers.ContentLength);

        if (accepted)
            Assert.Equal("#EXTM3U\n", await HlsProxy.ReadBoundedPlaylistAsync(content, limit, CancellationToken.None));
        else
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                HlsProxy.ReadBoundedPlaylistAsync(content, limit, CancellationToken.None));
    }

    private static string ResourceLine(string playlist) =>
        Assert.Single(playlist.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Where(line => !line.StartsWith('#')));

    private static HttpResponseMessage Playlist(string text) =>
        new(HttpStatusCode.OK) { Content = new StringContent(text, Encoding.UTF8, "application/vnd.apple.mpegurl") };

    private static HttpResponseMessage Media() =>
        new(HttpStatusCode.OK) { Content = new StringContent("media", new MediaTypeHeaderValue("video/mp4")) };

    private sealed class RecordingHandler(Func<Uri, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            return Task.FromResult(respond(request.RequestUri!));
        }
    }

    private sealed class ChunkedPlaylist : HttpContent
    {
        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            await stream.WriteAsync("#EXT"u8.ToArray());
            await stream.WriteAsync("M3U\n"u8.ToArray());
        }

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }
}
