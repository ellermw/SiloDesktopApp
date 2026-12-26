using System.Net;
using System.Net.Http.Headers;
using System.Text;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.DirectConnections;
using SiloPlayer.Player;
using SiloPlayer.Services;
using static SiloPlayer.Tests.DirectConnectionSamples;

namespace SiloPlayer.Tests;

/// <summary>
/// The app's own media fetchers over a direct session's handler: the HLS proxy, the progressive proxy and the in-process reader
/// read everything through the gateway, never leave the direct path on a redirect, and never retry a lost path or report it as
/// media trouble (which would lower the learned quality).
/// </summary>
public sealed class DirectConnectionFetcherTests
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(30);
    private const string Session = "/api/v2/playback/transcode/session";
    private const string Stream = "/api/v2/stream/session";

    private sealed class Rig : IAsyncDisposable
    {
        private readonly DirectConnectionGatewayClient _client;
        public DirectConnectionPipeHttpServer Server { get; } = new();
        public DirectConnectionRegularHandler Regular { get; } = new();
        public DirectMediaSessionTransport Transport { get; }
        public HttpClient Player { get; } = new(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = Bound };
        public int Troubles;
        public MediaRecoveryMeter Meter { get; }

        public Rig()
        {
            _client = new DirectConnectionGatewayClient(Server.Gateway(5));
            Transport = new DirectMediaSessionTransport(null, _client, new Uri(ServerUrl), 5);
            Meter = new MediaRecoveryMeter { OnMediaTrouble = _ => Interlocked.Increment(ref Troubles) };
        }

        public HttpMessageHandler Handler() => Transport.CreateHandler(Regular);

        public HlsProxy Hls() => new(ServerUrl + Session + "/master.m3u8", new Uri(ServerUrl), () => "account-token", Handler())
        {
            RecoveryMeter = Meter,
        };

        public DirectStreamProxy Progressive() => new(ServerUrl + Stream, new Uri(ServerUrl), () => "account-token",
            log: _ => { }, mediaHandler: Handler())
        {
            RecoveryMeter = Meter,
        };

        public async ValueTask DisposeAsync()
        {
            Player.Dispose();
            _client.Dispose();
            await Server.DisposeAsync();
        }
    }

    private static DirectConnectionPipeResponse Playlist(string body)
        => DirectConnectionPipeResponse.Ok(body, ("Content-Type", "application/vnd.apple.mpegurl"));

    private static string ResourceLine(string playlist)
        => playlist.Split('\n').Select(line => line.Trim()).Last(line => line.Length > 0 && line[0] != '#');

    [Fact]
    public async Task DirectConnectionHlsReadsPlaylistsAndSegmentsThroughTheGateway()
    {
        await using var rig = new Rig();
        rig.Server.Respond = request => request.Target.StartsWith(Session + "/master.m3u8", StringComparison.Ordinal)
            ? Playlist("#EXTM3U\n#EXT-X-MAP:URI=\"segment/init.mp4\"\n#EXTINF:2,\nsegment/seg_00001.m4s?st=reference\n")
            : DirectConnectionPipeResponse.Ok("media", ("Content-Type", "video/mp4"));
        using var proxy = rig.Hls();
        var root = new Uri(proxy.Start());
        var playlist = await rig.Player.GetStringAsync(root).WaitAsync(Bound);
        Assert.Equal("media", await rig.Player.GetStringAsync(new Uri(root, playlist.Split('"')[1])).WaitAsync(Bound));
        Assert.Equal("media", await rig.Player.GetStringAsync(new Uri(root, ResourceLine(playlist))).WaitAsync(Bound));

        var requests = rig.Server.Requests.ToArray();
        Assert.Equal(3, requests.Length);
        Assert.StartsWith(Session + "/master.m3u8?", requests[0].Target);
        Assert.Equal(Session + "/segment/init.mp4", requests[1].Target);
        Assert.Equal(Session + "/segment/seg_00001.m4s?st=reference", requests[2].Target);
        Assert.All(requests, request => Assert.Equal("Bearer account-token", request.Headers["Authorization"]));
        Assert.Empty(rig.Regular.Requests);
    }

    [Fact]
    public async Task DirectConnectionHlsNeverRetriesALostPath()
    {
        await using var rig = new Rig();
        rig.Server.Respond = _ => DirectConnectionPipeResponse.Answer(421, "Misdirected Request");
        using var proxy = rig.Hls();
        using var response = await rig.Player.GetAsync(proxy.Start()).WaitAsync(Bound);
        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.Single(rig.Server.Requests);
        Assert.Empty(rig.Regular.Requests);
        Assert.True(rig.Transport.IsUnavailable);
        Assert.Equal(0, rig.Troubles);
    }

    [Fact]
    public async Task DirectConnectionProgressiveReadsRangesThroughTheGateway()
    {
        await using var rig = new Rig();
        rig.Server.Respond = _ => new DirectConnectionPipeResponse(206, "Partial Content",
            [("Content-Range", "bytes 100-109/5000"), ("Accept-Ranges", "bytes")], "0123456789"u8.ToArray());
        using var proxy = rig.Progressive();
        using var request = new HttpRequestMessage(HttpMethod.Get, proxy.Start());
        request.Headers.Range = new RangeHeaderValue(100, 109);
        using var response = await rig.Player.SendAsync(request).WaitAsync(Bound);
        Assert.Equal(HttpStatusCode.PartialContent, response.StatusCode);
        Assert.Equal("0123456789", await response.Content.ReadAsStringAsync());
        var seen = Assert.Single(rig.Server.Requests);
        Assert.Equal(Stream, seen.Target);
        Assert.Equal("bytes=100-109", seen.Headers["Range"]);
        Assert.Equal("Bearer account-token", seen.Headers["Authorization"]);
        Assert.Empty(rig.Regular.Requests);
    }

    [Fact]
    public async Task DirectConnectionProgressiveNeverRetriesALostPath()
    {
        await using var rig = new Rig();
        rig.Server.Respond = _ => DirectConnectionPipeResponse.Answer(502, "Bad Gateway", (DirectConnectionGateway.ErrorHeader, "path_not_ready"));
        using var proxy = rig.Progressive();
        using var response = await rig.Player.GetAsync(proxy.Start()).WaitAsync(Bound);
        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.Single(rig.Server.Requests);
        Assert.Empty(rig.Regular.Requests);
        Assert.Equal(0, rig.Troubles);
    }

    [Fact]
    public async Task DirectConnectionPathLostInTheMiddleOfAProgressiveBodyEndsOnTheNextRequest()
    {
        await using var rig = new Rig();
        rig.Server.Respond = request => rig.Server.Requests.Count == 1
            ? new DirectConnectionPipeResponse(206, "Partial Content", [("Content-Range", "bytes 0-19/20")], "0123456789"u8.ToArray(), Cut: true)
            : DirectConnectionPipeResponse.Answer(502, "Bad Gateway", (DirectConnectionGateway.ErrorHeader, "path_not_ready"));
        using var proxy = rig.Progressive();
        using var request = new HttpRequestMessage(HttpMethod.Get, proxy.Start());
        request.Headers.Range = new RangeHeaderValue(0, 19);
        // The local answer ends short: the reader sees a broken body, not a finished one.
        await Assert.ThrowsAsync<HttpRequestException>(() => rig.Player.SendAsync(request).WaitAsync(Bound));
        var ranges = rig.Server.Requests.Select(seen => seen.Headers["Range"]).ToArray();
        Assert.Equal(new[] { "bytes=0-19", "bytes=10-19" }, ranges);
        Assert.True(rig.Transport.IsUnavailable);
        Assert.Empty(rig.Regular.Requests);
        // One interruption: the clean window starts over once, as for any outage, and the lost path adds nothing to it.
        Assert.Equal(1, rig.Troubles);
    }

    [Fact]
    public async Task DirectConnectionSidecarsReadThroughTheGatewayAndEndOnALostPath()
    {
        await using var rig = new Rig();
        rig.Server.Respond = _ => DirectConnectionPipeResponse.Ok("WEBVTT\n\n00:01.000 --> 00:02.000\nHello\n", ("Content-Type", "text/vtt"));
        using var http = new HttpClient(rig.Handler()) { Timeout = Timeout.InfiniteTimeSpan };
        var url = new Uri(ServerUrl + Stream + "/subtitles/0.vtt?file_id=42&token=account-token");
        var read = await SubtitleSidecarReader.ReadAsync(http, url, "srt", CancellationToken.None).WaitAsync(Bound);
        Assert.Equal(SubtitleSidecarReadOutcome.Ready, read.Outcome);
        Assert.Contains("Hello", Encoding.UTF8.GetString(read.Bytes!));
        Assert.Equal(Stream + "/subtitles/0.vtt?file_id=42&token=account-token", Assert.Single(rig.Server.Requests).Target);

        rig.Server.Respond = _ => DirectConnectionPipeResponse.Answer(421, "Misdirected Request");
        await Assert.ThrowsAsync<DirectMediaPathUnavailableException>(
            () => SubtitleSidecarReader.ReadAsync(http, url, "srt", CancellationToken.None).WaitAsync(Bound));
        Assert.Equal(2, rig.Server.Requests.Count);
        Assert.Empty(rig.Regular.Requests);
    }

    [Fact]
    public async Task DirectConnectionFetchersNeverFollowARedirectOffTheDirectPath()
    {
        await using var rig = new Rig();
        rig.Server.Respond = _ => DirectConnectionPipeResponse.Answer(302, "Found", ("Location", "https://media.example/stream/elsewhere"));
        using (var proxy = rig.Progressive())
        using (var response = await rig.Player.GetAsync(proxy.Start()).WaitAsync(Bound))
            Assert.Equal(HttpStatusCode.Found, response.StatusCode);
        using (var proxy = rig.Hls())
        using (var response = await rig.Player.GetAsync(proxy.Start()).WaitAsync(Bound))
            Assert.Equal(HttpStatusCode.Found, response.StatusCode);
        Assert.Equal(2, rig.Server.Requests.Count);
        Assert.Empty(rig.Regular.Requests);
        Assert.False(rig.Transport.IsUnavailable);
    }

    [Fact]
    public async Task DirectConnectionReaderReadsThroughTheGatewayAndEndsOnALostPath()
    {
        await using var rig = new Rig();
        rig.Server.Respond = _ => new DirectConnectionPipeResponse(206, "Partial Content",
            [("Content-Range", "bytes 0-9/10")], "0123456789"u8.ToArray());
        await Task.Run(() =>
        {
            using var reader = new DirectHttpReader(ServerUrl + "/stream/direct/signed", () => 0, rig.Handler);
            var buffer = new byte[10];
            var total = 0;
            for (int read; (read = reader.Read(buffer, 10)) > 0; total += read) { }
            Assert.Equal(10, total);
            Assert.Equal(10, reader.Length);
        }).WaitAsync(Bound);
        Assert.Equal("/stream/direct/signed", Assert.Single(rig.Server.Requests).Target);

        rig.Server.Respond = _ => DirectConnectionPipeResponse.Answer(421, "Misdirected Request");
        await Task.Run(() =>
        {
            using var reader = new DirectHttpReader(ServerUrl + "/stream/direct/signed", () => 0, rig.Handler);
            Assert.Throws<DirectMediaPathUnavailableException>(() => reader.Read(new byte[10], 10));
        }).WaitAsync(Bound);
        Assert.Equal(2, rig.Server.Requests.Count);
        Assert.Empty(rig.Regular.Requests);
    }
}
