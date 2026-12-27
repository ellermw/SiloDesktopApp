using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.LiveTv;
using SiloPlayer.Services.LiveTv;
using static SiloPlayer.Tests.LiveTv.LiveTsFixture;

namespace SiloPlayer.Tests.LiveTv;

public sealed class LiveHlsProxyTests
{
    private const string Grant = "THE-GRANT";
    private static readonly Uri Master = new($"https://server.test/api/v2/tv/live/s/{Grant}/master.m3u8");

    /// <summary>The server's delivery routes, with a playlist the test moves on.</summary>
    private sealed class Upstream : HttpMessageHandler
    {
        private int _playlists;
        public ConcurrentQueue<HttpRequestMessage> Requests { get; } = new();
        public Func<HttpResponseMessage?>? OnMaster { get; set; }
        public Func<int, HttpResponseMessage?>? OnPlaylist { get; set; }
        public Func<string, int, HttpResponseMessage?>? OnSegment { get; set; }
        public volatile int First;
        public volatile int Count = 4;
        public int Playlists => _playlists;
        private readonly ConcurrentDictionary<string, int> _asked = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Enqueue(request);
            await Task.Yield();
            var path = request.RequestUri!.AbsolutePath;
            var response = path.EndsWith("master.m3u8") ? OnMaster?.Invoke() ?? Text("#EXTM3U\n#EXT-X-STREAM-INF:BANDWIDTH=1\ne/3/index.m3u8?behind=6\n")
                : path.EndsWith("index.m3u8") ? OnPlaylist?.Invoke(Interlocked.Increment(ref _playlists)) ?? Text(Playlist())
                : OnSegment?.Invoke(Path.GetFileName(path), _asked.AddOrUpdate(path, 1, (_, asked) => asked + 1)) ?? Bytes(Segment(126_000 + 180_000 * Number(path)));
            response.RequestMessage = request;
            return response;
        }

        public static long Number(string path) => long.Parse(Path.GetFileNameWithoutExtension(path)[4..]);

        public string Playlist(int? breakAt = null)
        {
            var text = new StringBuilder($"#EXTM3U\n#EXT-X-VERSION:3\n#EXT-X-TARGETDURATION:2\n#EXT-X-START:TIME-OFFSET=-6.0\n#EXT-X-MEDIA-SEQUENCE:{First}\n");
            for (var i = First; i < First + Count; i++) text.Append(i == breakAt ? "#EXT-X-DISCONTINUITY\n" : "").Append($"#EXTINF:2.000,\nseg_{i:000000}.ts\n");
            return text.ToString();
        }

        public static HttpResponseMessage Text(string text) => new(HttpStatusCode.OK) { Content = new StringContent(text, Encoding.UTF8, "application/vnd.apple.mpegurl") };
        public static HttpResponseMessage Bytes(byte[] bytes) => new(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };
        public static HttpResponseMessage Problem(int status, string? type, double? retryAfter = null)
        {
            var response = new HttpResponseMessage((HttpStatusCode)status)
            {
                Content = new StringContent(type == null ? "<html>" : $$"""{"type":"https://siloserver.org/docs/api/v2/problems/{{type}}","status":{{status}}}""", Encoding.UTF8, "application/problem+json"),
            };
            if (retryAfter is { } seconds) response.Headers.RetryAfter = new(TimeSpan.FromSeconds(seconds));
            return response;
        }
    }

    private static readonly LiveRelayTimings Quick = new()
    {
        RetryFirst = TimeSpan.FromMilliseconds(5), RetryMost = TimeSpan.FromMilliseconds(20), SegmentGiveUp = TimeSpan.FromSeconds(3),
        PlaylistDeadline = TimeSpan.FromSeconds(3), FirstPlaylist = TimeSpan.FromSeconds(10), Pace = 0.02,
    };

    private sealed class Kit : IDisposable
    {
        public Upstream Upstream { get; }
        public LiveHlsProxy Proxy { get; }
        public HttpClient Player { get; } = new() { Timeout = TimeSpan.FromSeconds(20) };
        public Uri Address { get; }
        private readonly ConcurrentQueue<LiveRelayEvent> _events = new();
        private readonly TaskCompletionSource<LiveRelayEvent> _over = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Kit(Upstream? upstream = null, LiveRelayTimings? timings = null, long load = 7)
        {
            Upstream = upstream ?? new();
            Proxy = new(Master, load, Upstream, timings ?? Quick, new Uri("https://server.test"));
            Proxy.Raised += (_, what) =>
            {
                _events.Enqueue(what);
                if (what != LiveRelayEvent.Advanced) _over.TrySetResult(what);
            };
            Address = new(Proxy.Start());
        }

        public Task<LiveRelayEvent> Over => _over.Task.WaitAsync(TimeSpan.FromSeconds(10));
        public int Endings => _events.Count(what => what != LiveRelayEvent.Advanced);
        public Task<string> PlaylistAsync() => Player.GetStringAsync(Address);
        public static string[] Segments(string playlist) => [.. playlist.Split('\n').Where(line => line.StartsWith("seg/"))];
        public Task<HttpResponseMessage> SegmentAsync(long number) => Player.GetAsync(new Uri(Address, $"seg/{number}.ts{Address.Query}"));
        public async Task<byte[]> BytesAsync(long number)
        {
            using var response = await SegmentAsync(number);
            response.EnsureSuccessStatusCode();
            return await response.Content.ReadAsByteArrayAsync();
        }

        public void Dispose()
        {
            Proxy.Dispose();
            Player.Dispose();
        }
    }

    private static async Task Until(Func<bool> condition)
    {
        for (var i = 0; i < 1_000 && !condition(); i++) await Task.Delay(10);
        Assert.True(condition());
    }

    [Fact]
    public async Task ThePlayerGetsAMediaPlaylistOfLocalSegmentsAndNeverTheGrant()
    {
        using var kit = new Kit();
        Assert.Equal("/live/7/index.m3u8", kit.Address.AbsolutePath);
        var playlist = await kit.PlaylistAsync();
        Assert.StartsWith("#EXTM3U\n#EXT-X-VERSION:3\n#EXT-X-TARGETDURATION:2\n#EXT-X-MEDIA-SEQUENCE:0\n#EXT-X-START:TIME-OFFSET=-6\n#EXTINF:2.000,\nseg/0.ts?k=", playlist);
        Assert.Equal(4, Kit.Segments(playlist).Length);
        Assert.DoesNotContain(Grant, playlist + kit.Address);
        Assert.DoesNotContain("server.test", playlist);
        Assert.Equal(new LiveWindow(10, 18, 2, 6, true), kit.Proxy.Window);
        await kit.BytesAsync(0);
        // The address is used as it is given: the media playlist with its query, no header of the account, nothing added.
        var asked = kit.Upstream.Requests.ToArray();
        Assert.Equal($"/api/v2/tv/live/s/{Grant}/master.m3u8", asked[0].RequestUri!.PathAndQuery);
        Assert.Equal($"/api/v2/tv/live/s/{Grant}/e/3/index.m3u8?behind=6", asked[1].RequestUri!.PathAndQuery);
        Assert.All(asked, request => Assert.True(request.Headers.Authorization == null && !request.Headers.Contains("X-Profile-Id") && !request.RequestUri!.Query.Contains("silo_v")));
        Assert.All(asked, request => Assert.Equal(InstalledClientVersion.Current,
            request.Headers.TryGetValues("X-Silo-Client-Version", out var values) ? values.Single() : null));
    }

    [Fact]
    public async Task SegmentsComeOnOneTimelineAcrossADropoutWithTheirLength()
    {
        var upstream = new Upstream { OnSegment = (name, _) => Upstream.Bytes(Segment(126_000 + 180_000 * (Upstream.Number(name) % 2))) };
        upstream.OnPlaylist = _ => Upstream.Text(upstream.Playlist(breakAt: 2));
        using var kit = new Kit(upstream);
        var playlist = await kit.PlaylistAsync();
        Assert.DoesNotContain("DISCONTINUITY", playlist);
        for (var number = 0; number < 4; number++)
        {
            using var response = await kit.SegmentAsync(number);
            var bytes = await response.Content.ReadAsByteArrayAsync();
            Assert.Equal(Segment(0).Length, response.Content.Headers.ContentLength);
            Assert.Equal((10 + 2 * number) * 90_000, Read(bytes).Of(Video)[0]);
        }
        Assert.True(kit.Proxy.Window!.ReliableSeeks);
    }

    [Fact]
    public async Task ThePumpReadsOnByItselfAndThePlayerWaitsForWhatIsNew()
    {
        using var kit = new Kit();
        await kit.PlaylistAsync();
        // Nobody asks, and the edge moves on.
        kit.Upstream.First = 10;
        await Until(() => kit.Proxy.Window!.End > 18);
        Assert.Contains("#EXT-X-MEDIA-SEQUENCE:10\n", await kit.PlaylistAsync());
        // The same playlist is answered again after a while, not never.
        Assert.Contains("#EXT-X-MEDIA-SEQUENCE:10\n", await kit.PlaylistAsync());
        await Task.Delay(50);
        Assert.Contains("#EXT-X-MEDIA-SEQUENCE:10\n", await kit.PlaylistAsync());
    }

    [Fact]
    public async Task AskAgainIsRetriedInsideForThePlaylistsAndASegment()
    {
        var masters = 0;
        var upstream = new Upstream
        {
            OnMaster = () => ++masters < 4 ? Upstream.Problem(503, "dependency_unavailable", 0.01) : null,
            OnPlaylist = count => count < 3 ? count == 1 ? throw new HttpRequestException("lost") : Upstream.Text("<html>") : null,
            OnSegment = (_, count) => count < 4 ? count == 1 ? throw new HttpRequestException("lost") : Upstream.Problem(503, "dependency_unavailable", 0.01) : null,
        };
        using var kit = new Kit(upstream);
        Assert.Equal(4, Kit.Segments(await kit.PlaylistAsync()).Length);
        Assert.Equal(900_000, Read(await kit.BytesAsync(0)).Of(Video)[0]);
        Assert.Equal(0, kit.Endings);
    }

    [Theory]
    [InlineData(true, 410, "tv_epoch_retired", LiveRelayEvent.EpochRetired)]
    [InlineData(true, 410, "tv_session_ended", LiveRelayEvent.SessionGone)]
    [InlineData(true, 410, null, LiveRelayEvent.SessionGone)]
    [InlineData(true, 404, "not_found", LiveRelayEvent.SessionGone)]
    [InlineData(true, 501, "capability_unsupported", LiveRelayEvent.SessionGone)]
    [InlineData(false, 410, "tv_epoch_retired", LiveRelayEvent.EpochRetired)]
    [InlineData(false, 410, "tv_session_ended", LiveRelayEvent.SessionGone)]
    public async Task TheTwoEndingsAreToldApartOnceAndThePlayerKeepsWhatItHas(bool playlist, int status, string? type, LiveRelayEvent expected)
    {
        var over = false;
        var upstream = new Upstream
        {
            OnPlaylist = _ => playlist && Volatile.Read(ref over) ? Upstream.Problem(status, type) : null,
            OnSegment = (_, _) => !playlist ? Upstream.Problem(status, type) : null,
        };
        using var kit = new Kit(upstream);
        await kit.PlaylistAsync();
        Volatile.Write(ref over, true);
        if (!playlist)
        {
            using var refused = await kit.SegmentAsync(1);
            Assert.Equal(HttpStatusCode.NotFound, refused.StatusCode);
        }
        Assert.Equal(expected, await kit.Over);
        Assert.Equal(4, Kit.Segments(await kit.PlaylistAsync()).Length);
        await Task.Delay(100);
        Assert.Equal(1, kit.Endings);
    }

    [Theory]
    [InlineData("tv_epoch_retired")]
    [InlineData("tv_session_ended")]
    public async Task AnyGoneMasterMeansTheSessionIsRead(string type)
    {
        using var kit = new Kit(new() { OnMaster = () => Upstream.Problem(410, type) });
        Assert.Equal(LiveRelayEvent.SessionGone, await kit.Over);
        using var response = await kit.Player.GetAsync(kit.Address);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
    }

    [Fact]
    public async Task APlaylistThatStartsOverUnderItsAddressHasTheMasterReadAgain()
    {
        var upstream = new Upstream { First = 100 };
        using var kit = new Kit(upstream);
        await kit.PlaylistAsync();
        upstream.First = 0;
        Assert.Equal(LiveRelayEvent.EpochRetired, await kit.Over);
        Assert.Equal(18, kit.Proxy.Window!.End);
    }

    [Fact]
    public async Task ASegmentThatBreaksOffGoesOnWhereItBroke()
    {
        var whole = Segment(126_000, 60);
        var upstream = new Upstream
        {
            OnSegment = (_, count) =>
            {
                if (count == 3) return Upstream.Bytes(whole);
                var broken = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new Breaks(whole[..(count * 5_000)])) };
                broken.Content.Headers.ContentLength = whole.Length;
                return broken;
            },
        };
        using var kit = new Kit(upstream);
        await kit.PlaylistAsync();
        var bytes = await kit.BytesAsync(0);
        Assert.Equal(whole.Length, bytes.Length);
        Assert.Equal(60, Read(bytes).Of(Video).Length);
        Assert.Equal(900_000, Read(bytes).Of(Video)[0]);
    }

    [Fact]
    public async Task RepeatedPrefixesGiveUpAndReleaseAllSegmentPermits()
    {
        var whole = Segment(126_000, 60);
        var upstream = new Upstream
        {
            OnSegment = (name, _) =>
            {
                if (Upstream.Number(name) != 0) return null;
                var broken = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new Breaks(whole[..5_000])) };
                broken.Content.Headers.ContentLength = whole.Length;
                return broken;
            },
        };
        using var kit = new Kit(upstream, Quick with { SegmentGiveUp = TimeSpan.FromMilliseconds(300) });
        await kit.PlaylistAsync();
        var copies = Enumerable.Range(0, 4).Select(_ => Assert.ThrowsAsync<HttpRequestException>(() => kit.BytesAsync(0)));
        await Task.WhenAll(copies).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(upstream.Requests.Count(request => request.RequestUri!.AbsolutePath.EndsWith("seg_000000.ts", StringComparison.Ordinal)) > 4);
        Assert.NotEmpty(await kit.BytesAsync(1).WaitAsync(TimeSpan.FromSeconds(5)));
    }

    /// <summary>A body whose connection is lost after these bytes.</summary>
    private sealed class Breaks(byte[] bytes) : MemoryStream(bytes)
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            => await base.ReadAsync(buffer, cancellationToken) is > 0 and var read ? read : throw new IOException("connection lost");
    }

    [Fact]
    public async Task ASegmentThatStaysAwayIsGivenUpAndOneThatIsGoneIsSaidToBe()
    {
        var upstream = new Upstream { OnSegment = (name, _) => Upstream.Number(name) == 1 ? Upstream.Problem(404, "not_found") : Upstream.Problem(503, "dependency_unavailable") };
        using var kit = new Kit(upstream, Quick with { SegmentGiveUp = TimeSpan.FromMilliseconds(200) });
        await kit.PlaylistAsync();
        using var late = await kit.SegmentAsync(0);
        using var gone = await kit.SegmentAsync(1);
        using var unknown = await kit.SegmentAsync(99);
        Assert.Equal((HttpStatusCode.GatewayTimeout, HttpStatusCode.NotFound, HttpStatusCode.NotFound), (late.StatusCode, gone.StatusCode, unknown.StatusCode));
        Assert.Equal(0, kit.Endings);
    }

    [Fact]
    public async Task APlayerThatTakesNothingForAWhileStillGetsTheWholeSegment()
    {
        // More than the sockets between them hold, so the relay waits for the player.
        var whole = Segment(126_000, 30_000);
        using var kit = new Kit(new() { OnSegment = (_, _) => Upstream.Bytes(whole) }, Quick with { SegmentGiveUp = TimeSpan.FromMilliseconds(300) });
        await kit.PlaylistAsync();
        using var response = await kit.Player.GetAsync(new Uri(kit.Address, "seg/0.ts" + kit.Address.Query), HttpCompletionOption.ResponseHeadersRead);
        await Task.Delay(900);
        Assert.Equal(whole.Length, (await response.Content.ReadAsByteArrayAsync()).Length);
    }

    [Fact]
    public async Task ASegmentWithTimesThatCannotBeMovedMakesSeeksUnreliable()
    {
        byte[] sound = [.. Packet(AudioPid, true, Pes(Audio, 5_000))];
        using var kit = new Kit(new() { OnSegment = (_, _) => Upstream.Bytes(sound) });
        await kit.PlaylistAsync();
        Assert.Equal(sound, await kit.BytesAsync(0));
        await Until(() => !kit.Proxy.Window!.ReliableSeeks);
    }

    [Theory]
    [InlineData("/live/6/index.m3u8?k={k}")]
    [InlineData("/live/7/index.m3u8?k=wrong")]
    [InlineData("/live/7/index.m3u8")]
    [InlineData("/live/7/master.m3u8?k={k}")]
    [InlineData("/live/7/seg/x.ts?k={k}")]
    [InlineData("/live/7/seg/-1.ts?k={k}")]
    [InlineData("/?k={k}")]
    public async Task AnotherLoadOrAStrangerFindsNothing(string target)
    {
        using var kit = new Kit();
        await kit.PlaylistAsync();
        using var response = await kit.Player.GetAsync(new Uri(kit.Address, target.Replace("{k}", kit.Address.Query[3..])));
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task TakesTheWholeSegmentRangeAsPlayersAskItAndNoOther()
    {
        using var kit = new Kit();
        await kit.PlaylistAsync();
        foreach (var (from, status) in new[] { (0L, HttpStatusCode.OK), (500L, HttpStatusCode.RequestedRangeNotSatisfiable) })
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(kit.Address, "seg/0.ts" + kit.Address.Query));
            request.Headers.Range = new RangeHeaderValue(from, null);
            using var response = await kit.Player.SendAsync(request);
            Assert.Equal(status, response.StatusCode);
        }
        using var post = await kit.Player.PostAsync(kit.Address, null);
        Assert.Equal(HttpStatusCode.MethodNotAllowed, post.StatusCode);
    }

    [Theory]
    [InlineData("master")]
    [InlineData("playlist")]
    [InlineData("segment")]
    public async Task StoppingReleasesEveryOpenRequestAtOnceWhileTheUpstreamHangs(string what)
    {
        var hanging = new Hanging(what);
        var proxy = new LiveHlsProxy(Master, 1, hanging, new());
        var raised = 0;
        proxy.Raised += (_, _) => Interlocked.Increment(ref raised);
        var address = new Uri(proxy.Start());
        using var player = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
        if (what == "segment") await player.GetStringAsync(address);
        var waiting = player.GetAsync(what == "segment" ? new Uri(address, "seg/0.ts" + address.Query) : address);
        await hanging.Reached.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await Task.Delay(100);
        Assert.False(waiting.IsCompleted);
        var before = raised;
        var elapsed = System.Diagnostics.Stopwatch.StartNew();
        proxy.Stop();
        proxy.Stop();
        await Assert.ThrowsAnyAsync<HttpRequestException>(() => waiting);
        await proxy.Stopped.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(elapsed.Elapsed < TimeSpan.FromSeconds(3), $"took {elapsed.Elapsed}");
        Assert.Equal(before, raised);
        // The port is closed.
        await Assert.ThrowsAnyAsync<SocketException>(async () =>
        {
            using var late = new TcpClient();
            await late.ConnectAsync(IPAddress.Loopback, address.Port);
        });
    }

    /// <summary>An upstream that takes a request and never answers it.</summary>
    private sealed class Hanging(string what) : HttpMessageHandler
    {
        public TaskCompletionSource Reached { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            var kind = path.EndsWith("master.m3u8") ? "master" : path.EndsWith(".m3u8") ? "playlist" : "segment";
            if (kind == what)
            {
                Reached.TrySetResult();
                await Task.Delay(Timeout.Infinite, ct);
            }
            return new(HttpStatusCode.OK)
            {
                RequestMessage = request,
                Content = new StringContent(kind == "master" ? "#EXTM3U\n#EXT-X-STREAM-INF:BANDWIDTH=1\ne/1/index.m3u8\n" : "#EXTM3U\n#EXT-X-TARGETDURATION:2\n#EXTINF:2,\nseg_000000.ts\n"),
            };
        }
    }

    [Fact]
    public async Task TheRelaysOwnLogNamesNoAddress()
    {
        var directory = Path.Combine(Path.GetTempPath(), "silo-live-relay-" + Guid.NewGuid().ToString("N"));
        try
        {
            using (LocalLog.BeginOperation("live-relay-test", directory))
            {
                using var kit = new Kit(new() { OnPlaylist = count => count < 3 ? throw new HttpRequestException($"no route to {Master}") : Upstream.Problem(410, "tv_session_ended") });
                await kit.Over;
            }
            await Until(() => Directory.Exists(directory) && Directory.GetFiles(directory).Length > 0);
            await Task.Delay(200);
            var text = string.Concat(Directory.GetFiles(directory).Select(File.ReadAllText));
            Assert.Contains("load 7 over: SessionGone", text);
            Assert.DoesNotContain(Grant, text);
            Assert.DoesNotContain("server.test", text);
        }
        finally { if (Directory.Exists(directory)) Directory.Delete(directory, true); }
    }
}
