using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Text;
using SiloPlayer.Core.Models.Playback;
using SiloPlayer.Core.Services.LiveTv;
using SiloPlayer.Services.LiveTv;

namespace SiloPlayer.Tests.LiveTv;

/// <summary>The relay with a channel's own HEVC: two playlists, init files, and one timeline for both.</summary>
public sealed class LiveHevcRelayTests
{
    private static readonly Uri Master = new("https://server.test/api/v2/tv/live/s/THE-GRANT/master.m3u8");
    private static readonly LiveRelayTimings Quick = new()
    {
        RetryFirst = TimeSpan.FromMilliseconds(5), RetryMost = TimeSpan.FromMilliseconds(20), SegmentGiveUp = TimeSpan.FromSeconds(3),
        PlaylistDeadline = TimeSpan.FromSeconds(3), FirstPlaylist = TimeSpan.FromSeconds(10), Pace = 0.02,
    };

    /// <summary>Six segments in two runs: the source came back with another encoder before the fourth.</summary>
    private sealed class Upstream : HttpMessageHandler
    {
        private readonly LiveTvHevcStream[] _runs = [new(64, 64, 210, false), new(64, 64, 210, false, setup: 5)];
        private readonly (byte[] Picture, byte[] Sound)[] _segments;
        public ConcurrentQueue<string> Asked { get; } = new();
        public Func<string, HttpResponseMessage?>? Instead { get; init; }
        public volatile int Listed = 6;
        public volatile int SoundListed = 6;
        public int SoundFirst { get; init; }
        public int TargetDuration { get; init; } = 2;

        public Upstream() => _segments = [.. Enumerable.Range(0, 6).Select(number => _runs[number / 3].Segment(50))];

        public byte[] Picture(int number) => _segments[number].Picture;
        public byte[] Sound(int number) => _segments[number].Sound;
        public byte[] Init(int run) => _runs[run].PictureInit();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            await Task.Yield();
            var name = Path.GetFileName(request.RequestUri!.AbsolutePath);
            Asked.Enqueue(name);
            var response = Instead?.Invoke(name) ?? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Answer(name)) };
            response.RequestMessage = request;
            return response;
        }

        private byte[] Answer(string name) => name switch
        {
            "master.m3u8" => Encoding.UTF8.GetBytes("#EXTM3U\n#EXT-X-VERSION:7\n#EXT-X-MEDIA:TYPE=AUDIO,GROUP-ID=\"sound\",NAME=\"sound\",AUTOSELECT=YES,DEFAULT=YES,CHANNELS=\"2\",URI=\"e/1000001/sound.m3u8?behind=6\"\n#EXT-X-STREAM-INF:BANDWIDTH=1,CODECS=\"hvc1.1.6.L153.90,mp4a.40.2\",AUDIO=\"sound\"\ne/1000001/index.m3u8?behind=6\n"),
            "index.m3u8" => Playlist("", Listed),
            "sound.m3u8" => Playlist("sound_", SoundListed, SoundFirst),
            _ when name.StartsWith("sound_init") => LiveTvHevcStream.SoundInit(),
            _ when name.StartsWith("init") => Init(int.Parse(name[5..11]) - 1),
            _ when name.StartsWith("sound") => Sound(int.Parse(name[10..16])),
            _ => Picture(int.Parse(name[4..10])),
        };

        private byte[] Playlist(string prefix, int count, int first = 0)
        {
            var text = new StringBuilder($"#EXTM3U\n#EXT-X-VERSION:7\n#EXT-X-TARGETDURATION:{TargetDuration}\n#EXT-X-START:TIME-OFFSET=-6.0\n#EXT-X-MEDIA-SEQUENCE:{first}\n");
            for (var i = first; i < count; i++)
            {
                if (i == 3) text.Append("#EXT-X-DISCONTINUITY\n");
                if (i == first || i % 3 == 0) text.Append($"#EXT-X-MAP:URI=\"{prefix}init_{i / 3 + 1:000000}.mp4\"\n");
                text.Append($"#EXTINF:2.000000,\n{prefix}seg_{i:000000}.m4s\n");
            }
            return Encoding.UTF8.GetBytes(text.ToString());
        }
    }

    private sealed class Kit : IDisposable
    {
        public Upstream Upstream { get; }
        public LiveHlsProxy Proxy { get; }
        public HttpClient Player { get; } = new() { Timeout = TimeSpan.FromSeconds(20) };
        public Uri Address { get; }
        private readonly TaskCompletionSource<LiveRelayEvent> _over = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<LiveRelayEvent> Over => _over.Task.WaitAsync(TimeSpan.FromSeconds(10));

        public bool Retired => _over.Task.IsCompleted;

        public Kit(Upstream? upstream = null, LiveRelayTimings? timings = null, LiveHlsProxy? previous = null, ChannelKit? channel = null)
        {
            Upstream = upstream ?? new();
            Proxy = new(Master, channel == null ? 7 : 1, Upstream, timings ?? Quick);
            if (previous != null) Proxy.ContinueFrom(previous);
            Proxy.Raised += (_, what) => { if (what != LiveRelayEvent.Advanced) _over.TrySetResult(what); };
            if (channel == null) Address = new(Proxy.Start());
            else
            {
                channel.CreateRelay = (_, _) => Proxy;
                channel.Player.Start("a");
                channel.Clock.Flush();
                channel.CreateRelay = null;
                Address = new(channel.Screen.Current!);
            }
        }

        public Task<HttpResponseMessage> GetAsync(string name) => Player.GetAsync(new Uri(Address, name + Address.Query));
        public async Task<string> TextAsync(string name) => (await (await GetAsync(name)).EnsureSuccessStatusCode().Content.ReadAsStringAsync()).Replace(Address.Query, "?k");
        public async Task<byte[]> BytesAsync(string name) => await (await GetAsync(name)).EnsureSuccessStatusCode().Content.ReadAsByteArrayAsync();
        public void Dispose() { Proxy.Dispose(); Player.Dispose(); }
    }

    private static HttpResponseMessage Problem(int status, string type) => new((HttpStatusCode)status)
    {
        Content = new StringContent($$"""{"type":"https://siloserver.org/docs/api/v2/problems/{{type}}"}""", Encoding.UTF8, "application/problem+json"),
    };

    private static double FirstPicture(byte[] segment) => LiveMp4Reader.Read(segment).First(LiveTvHevcStream.PictureScale);
    private static double FirstSound(byte[] segment) => LiveMp4Reader.Read(segment).First(LiveTvHevcStream.SoundScale);

    [Fact]
    public async Task ThePlayerIsGivenAMasterWithThePictureFirstAndASoundOfItsOwn()
    {
        using var kit = new Kit();
        Assert.Equal("#EXTM3U\n#EXT-X-VERSION:7\n#EXT-X-STREAM-INF:BANDWIDTH=1,AUDIO=\"sound\"\npicture.m3u8?k\n"
            + "#EXT-X-MEDIA:TYPE=AUDIO,GROUP-ID=\"sound\",NAME=\"sound\",AUTOSELECT=YES,DEFAULT=YES,URI=\"sound.m3u8?k\"\n", await kit.TextAsync("index.m3u8"));
        var picture = await kit.TextAsync("picture.m3u8");
        Assert.StartsWith("#EXTM3U\n#EXT-X-VERSION:7\n#EXT-X-TARGETDURATION:2\n#EXT-X-MEDIA-SEQUENCE:0\n#EXT-X-START:TIME-OFFSET=-6\n#EXT-X-MAP:URI=\"init/1.mp4?k\"\n#EXTINF:2.000,\nseg/0.m4s?k\n#EXTINF:2.000,\nseg/1.m4s?k\n", picture);
        Assert.DoesNotContain("DISCONTINUITY", picture);
        Assert.Equal(2, picture.Split("EXT-X-MAP").Length - 1);
        var sound = await kit.TextAsync("sound.m3u8");
        Assert.Equal(6, sound.Split("\nsound/").Length - 1);
        Assert.Equal(2, sound.Split("EXT-X-MAP").Length - 1);
        Assert.DoesNotContain("server.test", picture + sound);
        Assert.DoesNotContain("THE-GRANT", picture + sound);
        Assert.Equal(new LiveWindow(10, 22, 2, 6, true), kit.Proxy.Window);
        Assert.Equal(kit.Upstream.Init(0), await kit.BytesAsync("init/1.mp4"));
    }

    [Fact]
    public async Task PicturesAndSoundOfBothRunsStandOnOneTimeline()
    {
        using var kit = new Kit();
        await kit.TextAsync("picture.m3u8");
        for (var number = 0; number < 6; number++)
        {
            using var response = await kit.Player.GetAsync(new Uri(kit.Address, $"seg/{number}.m4s" + kit.Address.Query), HttpCompletionOption.ResponseHeadersRead);
            // It grows on its way, so its length is not promised.
            Assert.Null(response.Content.Headers.ContentLength);
            var picture = await response.Content.ReadAsByteArrayAsync();
            Assert.Equal(10 + 2 * number, FirstPicture(picture), 6);
            Assert.Equal([32, 33, 34, 19], LiveMp4Reader.Units(LiveMp4Reader.Read(picture).Samples[0].Data));
            var sound = await kit.BytesAsync($"sound/{number}.m4s");
            Assert.Equal(kit.Upstream.Sound(number).Length, sound.Length);
            Assert.InRange(FirstSound(sound), 10 + 2 * number, 10 + 2 * number + 0.022);
        }
        Assert.True(kit.Proxy.Window!.ReliableSeeks);
        Assert.Equal(6, kit.Proxy.PicturesSent);
        Assert.False(kit.Proxy.PictureDeliveryFailed);
        // Each init file is read once, however many segments are behind it.
        Assert.Equal(4, kit.Upstream.Asked.Count(name => name.Contains("init")));
    }

    [Fact]
    public async Task ShortSegmentsAndRepeatRequestsDoNotBridgeAnOutageUnderALongerTarget()
    {
        const string playlist = "#EXTM3U\n#EXT-X-TARGETDURATION:6\n#EXT-X-MAP:URI=\"init_000001.mp4\"\n"
            + "#EXTINF:6,\nseg_000000.m4s\n#EXTINF:2,\nseg_000001.m4s\n#EXTINF:2,\nseg_000002.m4s\n";
        using var relay = new LiveHlsProxy(Master, 1, new Upstream
        {
            Instead = name => name == "index.m3u8" ? new(HttpStatusCode.OK) { Content = new StringContent(playlist) } : null,
        }, Quick);
        var channel = LiveHevcPlaybackTests.Kit();
        channel.CreateRelay = (_, _) => relay;
        channel.Player.Start("a");
        channel.Clock.Flush();
        using var player = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
        var address = new Uri(channel.Screen.Current!);
        await player.GetStringAsync(address);
        Task<byte[]> Get(int number) => player.GetByteArrayAsync(new Uri(address, $"seg/{number}.m4s" + address.Query));
        await Get(1);
        channel.Clock.Advance(8_500);
        await Get(1);
        Assert.Equal(2, relay.PictureSecondsSent);
        await Get(2);
        channel.Clock.Advance(500);
        Assert.Equal(4, relay.PictureSecondsSent);
        Assert.Single(channel.Starts);
        // Even enough media in total cannot count the wait before the second delivery.
        await Get(0);
        channel.Clock.Advance(500);
        Assert.Equal(10, relay.PictureSecondsSent);
        Assert.Single(channel.Starts);
    }

    [Theory]
    [InlineData(6_000, true)]
    [InlineData(8_500, false)]
    public async Task AlternatingSegmentLengthsRevealASilentDecoderUnlessDeliveryStops(int gapMs, bool fallback)
    {
        const string playlist = "#EXTM3U\n#EXT-X-TARGETDURATION:6\n#EXT-X-MAP:URI=\"init_000001.mp4\"\n"
            + "#EXTINF:2,\nseg_000000.m4s\n#EXTINF:6,\nseg_000001.m4s\n#EXTINF:2,\nseg_000002.m4s\n"
            + "#EXTINF:6,\nseg_000003.m4s\n#EXTINF:2,\nseg_000004.m4s\n";
        var channel = LiveHevcPlaybackTests.Kit();
        using var kit = new Kit(new()
        {
            Instead = name => name == "index.m3u8" ? new(HttpStatusCode.OK) { Content = new StringContent(playlist) } : null,
        }, channel: channel);
        await kit.TextAsync("picture.m3u8");
        for (var i = 0; i < 3; i++) await kit.BytesAsync($"seg/{i}.m4s");
        Assert.Equal(10, kit.Proxy.PictureDelivery.Seconds);
        channel.Clock.Advance(gapMs);
        await kit.BytesAsync("seg/3.m4s");
        channel.Clock.Advance(2_000);
        Assert.Single(channel.Starts);
        await kit.BytesAsync("seg/4.m4s");
        channel.Clock.Advance(500);
        Assert.Equal(fallback ? 2 : 1, channel.Starts.Count);
        if (fallback) Assert.Empty(channel.Starts[1].Body.ClientCapabilities);
    }

    [Fact]
    public async Task EightBufferedSecondsCannotCoverAGapBeforeTheNextShortSegment()
    {
        var channel = LiveHevcPlaybackTests.Kit();
        using var kit = new Kit(new() { TargetDuration = 6 }, channel: channel);
        await kit.TextAsync("picture.m3u8");
        for (var i = 0; i < 4; i++) await kit.BytesAsync($"seg/{i}.m4s");
        Assert.Equal(8, kit.Proxy.PictureDelivery.Seconds);
        channel.Clock.Advance(8_500);
        await kit.BytesAsync("seg/4.m4s");
        channel.Clock.Advance(500);
        Assert.Equal(10, kit.Proxy.PictureDelivery.Seconds);
        Assert.Single(channel.Starts);
    }

    [Fact]
    public async Task AShorterUnknownLengthRetryCannotCompleteAnEarlierFragment()
    {
        var fragment = new LiveTvHevcStream(64, 64, 210, false).Segment(50).Picture;
        var attempts = 0;
        using var kit = new Kit(new()
        {
            Instead = name =>
            {
                if (name != "seg_000000.m4s") return null;
                var first = Interlocked.Increment(ref attempts) == 1;
                var content = new StreamContent(new StreamingPicture(first ? fragment : fragment[..^1], first));
                return new(HttpStatusCode.OK) { Content = content };
            },
        });
        await kit.TextAsync("picture.m3u8");
        Assert.NotEmpty(await kit.BytesAsync("seg/0.m4s"));
        Assert.Equal(2, attempts);
        Assert.Equal(0, kit.Proxy.PicturesSent);
        Assert.Equal(0, kit.Proxy.PictureSecondsSent);
        Assert.True(kit.Proxy.PictureDeliveryFailed);
    }

    private sealed class StreamingPicture(byte[] bytes, bool interrupted) : MemoryStream(bytes)
    {
        public override bool CanSeek => false; // StreamContent must not infer a Content-Length.
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            => interrupted && Position == Length ? ValueTask.FromException<int>(new IOException("Interrupted between fragments"))
                : base.ReadAsync(buffer, cancellationToken);
    }

    [Theory]
    [InlineData(false, 8_500)]
    [InlineData(true, 8_500)]
    [InlineData(true, 6_000)]
    public async Task AShortBurstCannotBridgeAnOutageOrAnInterruptedPicture(bool interrupted, int gapMs)
    {
        const string playlist = "#EXTM3U\n#EXT-X-TARGETDURATION:6\n#EXT-X-MAP:URI=\"init_000001.mp4\"\n"
            + "#EXTINF:2,\nseg_000000.m4s\n#EXTINF:2,\nseg_000001.m4s\n#EXTINF:2,\nseg_000002.m4s\n"
            + "#EXTINF:2,\nseg_000003.m4s\n#EXTINF:2,\nseg_000004.m4s\n#EXTINF:6,\nseg_000005.m4s\n";
        var channel = LiveHevcPlaybackTests.Kit();
        var attempts = 0;
        using var kit = new Kit(new()
        {
            Instead = name =>
            {
                if (name == "index.m3u8") return new(HttpStatusCode.OK) { Content = new StringContent(playlist) };
                if (!interrupted || name != "seg_000003.m4s") return null;
                return Interlocked.Increment(ref attempts) switch
                {
                    1 => new(HttpStatusCode.OK) { Content = new StreamContent(new StreamingPicture([1, 2, 3], true)) },
                    2 => Problem(404, "not_found"),
                    _ => null,
                };
            },
        }, channel: channel);
        await kit.TextAsync("picture.m3u8");
        for (var i = 0; i < 3; i++) await kit.BytesAsync($"seg/{i}.m4s");
        channel.Clock.Advance(gapMs);
        if (interrupted) await kit.BytesAsync("seg/3.m4s");
        Assert.Equal(interrupted, kit.Proxy.PictureDeliveryFailed);
        // Even a successful repeat of the very same sequence cannot erase the failure between samples.
        await kit.BytesAsync("seg/3.m4s");
        channel.Clock.Advance(2_500);
        Assert.Single(channel.Starts);
        await kit.BytesAsync("seg/4.m4s");
        channel.Clock.Advance(500);
        Assert.Equal(10, kit.Proxy.PictureSecondsSent);
        Assert.Single(channel.Starts);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SkippedOrFailedPicturesBreakTheObservationInterval(bool failed)
    {
        const string playlist = "#EXTM3U\n#EXT-X-TARGETDURATION:4\n#EXT-X-MAP:URI=\"init_000001.mp4\"\n"
            + "#EXTINF:4,\nseg_000000.m4s\n#EXTINF:4,\nseg_000001.m4s\n#EXTINF:4,\nseg_000002.m4s\n"
            + "#EXTINF:4,\nseg_000003.m4s\n#EXTINF:4,\nseg_000004.m4s\n";
        var channel = LiveHevcPlaybackTests.Kit();
        using var kit = new Kit(new()
        {
            Instead = name => name == "index.m3u8" ? new(HttpStatusCode.OK) { Content = new StringContent(playlist) }
                : name is "seg_000001.m4s" or "seg_000003.m4s" ? Problem(404, "not_found") : null,
        }, channel: channel);
        await kit.TextAsync("picture.m3u8");
        await kit.BytesAsync("seg/0.m4s");
        for (var i = 1; i <= 3; i += 2)
        {
            channel.Clock.Advance(4_000);
            if (failed)
            {
                using var missing = await kit.GetAsync($"seg/{i}.m4s");
                Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
            }
            await kit.BytesAsync($"seg/{i + 1}.m4s");
        }
        channel.Clock.Advance(500);
        Assert.Equal(12, kit.Proxy.PictureSecondsSent);
        Assert.Equal(4, kit.Proxy.PictureDelivery.Seconds);
        Assert.Single(channel.Starts);
    }

    [Fact]
    public async Task FreshUninterruptedDeliveryAfterFailureCanStillRevealASilentDecoder()
    {
        var channel = LiveHevcPlaybackTests.Kit();
        using var kit = new Kit(new() { Instead = name => name == "seg_000000.m4s" ? Problem(404, "not_found") : null }, channel: channel);
        await kit.TextAsync("picture.m3u8");
        using var missing = await kit.GetAsync("seg/0.m4s");
        Assert.True(kit.Proxy.PictureDeliveryFailed);
        for (var i = 1; i <= 5; i++)
        {
            Assert.Single(channel.Starts);
            await kit.BytesAsync($"seg/{i}.m4s");
            channel.Clock.Advance(2_000);
        }
        Assert.Equal(2, channel.Starts.Count);
        Assert.Empty(channel.Starts[1].Body.ClientCapabilities);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MissingPictureInitAfterGoodMediaRetriesHevc(bool audioOnly)
    {
        var channel = LiveHevcPlaybackTests.Kit();
        using var kit = new Kit(new()
        {
            Instead = name => name is "init_000002.mp4" or "sound_init_000002.mp4" ? Problem(404, "not_found") : null,
        }, channel: channel);
        await kit.TextAsync("picture.m3u8");
        await kit.BytesAsync("seg/0.m4s");
        Assert.Equal(1, kit.Proxy.PicturesSent);
        using var head = new HttpRequestMessage(HttpMethod.Head, new Uri(kit.Address, "init/3.mp4" + kit.Address.Query));
        using var probe = await kit.Player.SendAsync(head);
        using var sound = await kit.GetAsync("init/4.mp4");
        Assert.Equal(HttpStatusCode.NotFound, probe.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, sound.StatusCode);
        Assert.False(kit.Proxy.PictureDeliveryFailed);
        using var picture = await kit.GetAsync("init/3.mp4");
        Assert.Equal(HttpStatusCode.NotFound, picture.StatusCode);
        Assert.True(kit.Proxy.PictureDeliveryFailed);
        Assert.True(kit.Proxy.Window!.ReliableSeeks);
        if (audioOnly)
        {
            channel.Screen.HasVideo = false;
            channel.Player.OnFileLoaded();
        }
        else channel.Player.OnInputFailed(kit.Proxy.Load, PlaybackRouteFailure.NothingToPlay);
        channel.Clock.Advance(2_000);
        Assert.Equal(["s1"], channel.Reads);
        Assert.NotEmpty(Assert.Single(channel.Starts).Body.ClientCapabilities);
    }

    [Fact]
    public async Task UnreadablePictureInitRestartsTheObservationEvenWhenServedSuccessfully()
    {
        const string playlist = "#EXTM3U\n#EXT-X-TARGETDURATION:4\n#EXT-X-MAP:URI=\"init_000001.mp4\"\n"
            + "#EXTINF:4,\nseg_000000.m4s\n#EXTINF:4,\nseg_000001.m4s\n#EXTINF:4,\nseg_000002.m4s\n"
            + "#EXT-X-MAP:URI=\"init_000002.mp4\"\n#EXTINF:4,\nseg_000003.m4s\n";
        var channel = LiveHevcPlaybackTests.Kit();
        using var kit = new Kit(new()
        {
            Instead = name => name == "index.m3u8" ? new(HttpStatusCode.OK) { Content = new StringContent(playlist) }
                : name == "init_000002.mp4" ? new(HttpStatusCode.OK) { Content = new ByteArrayContent([]) } : null,
        }, channel: channel);
        await kit.TextAsync("picture.m3u8");
        await kit.BytesAsync("seg/0.m4s");
        channel.Clock.Advance(4_000);
        await kit.BytesAsync("seg/1.m4s");
        channel.Clock.Advance(4_000);
        var before = kit.Proxy.PictureDelivery;
        using var head = new HttpRequestMessage(HttpMethod.Head, new Uri(kit.Address, "init/3.mp4" + kit.Address.Query));
        using var probe = await kit.Player.SendAsync(head);
        Assert.Equal(before, kit.Proxy.PictureDelivery);
        Assert.Empty(await kit.BytesAsync("init/3.mp4"));
        await kit.BytesAsync("seg/2.m4s");
        channel.Clock.Advance(500);
        Assert.Equal(new LivePictureDelivery(before.Generation + 1, 4, 4, true), kit.Proxy.PictureDelivery);
        Assert.Single(channel.Starts);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AudioAloneWithoutAPictureSegmentRetriesHevc(bool wrongTrack)
    {
        var channel = LiveHevcPlaybackTests.Kit();
        using var kit = new Kit(new()
        {
            Instead = name => wrongTrack && name == "init_000001.mp4" ? new(HttpStatusCode.OK) { Content = new ByteArrayContent(LiveTvHevcStream.SoundInit()) } : null,
        }, channel: channel);
        await kit.TextAsync("picture.m3u8");
        await kit.BytesAsync("init/1.mp4");
        Assert.Equal(wrongTrack, kit.Proxy.PictureDeliveryFailed);
        Assert.Equal(0, kit.Proxy.PicturesSent);
        channel.Screen.HasVideo = false;
        channel.Player.OnFileLoaded();
        channel.Clock.Advance(wrongTrack ? 2_000 : 10_000);
        Assert.Equal(["s1"], channel.Reads);
        Assert.NotEmpty(Assert.Single(channel.Starts).Body.ClientCapabilities);
    }

    [Fact]
    public async Task AVideoTrackDroppedBeforeTheFirstPictureCompletesFallsBackOnceItArrives()
    {
        var channel = LiveHevcPlaybackTests.Kit();
        using var kit = new Kit(channel: channel);
        await kit.TextAsync("picture.m3u8");
        await kit.BytesAsync("init/1.mp4");
        channel.Screen.HasVideo = false;
        channel.Player.OnFileLoaded();
        channel.Clock.Advance(500);
        Assert.Equal(0, kit.Proxy.PicturesSent);
        Assert.Single(channel.Starts);
        await kit.BytesAsync("seg/0.m4s");
        channel.Clock.Advance(500);
        Assert.Empty(channel.Reads);
        Assert.Equal(2, channel.Starts.Count);
        Assert.Empty(channel.Starts[1].Body.ClientCapabilities);
    }

    [Theory]
    [InlineData("sound_init_000001.mp4")]
    [InlineData("sound_seg_000000.m4s")]
    public async Task UnreliableSoundDoesNotHideADecoderThatGaveUpOnDeliveredPictures(string broken)
    {
        var channel = LiveHevcPlaybackTests.Kit();
        using var kit = new Kit(new()
        {
            // Without a Content-Length the client waits for EOF, after the retimer reports failure.
            Instead = name => name == broken ? new(HttpStatusCode.OK) { Content = new StreamContent(new StreamingPicture([1, 2, 3], false)) } : null,
        }, channel: channel);
        await kit.TextAsync("picture.m3u8");
        await kit.BytesAsync("sound/0.m4s");
        await kit.BytesAsync("seg/0.m4s");
        Assert.False(kit.Proxy.Window!.ReliableSeeks);
        Assert.False(kit.Proxy.PictureDeliveryFailed);
        Assert.Equal(1, kit.Proxy.PicturesSent);
        channel.Screen.HasVideo = false;
        channel.Player.OnFileLoaded();
        channel.Clock.Advance(500);
        Assert.Equal(2, channel.Starts.Count);
        Assert.Empty(channel.Starts[1].Body.ClientCapabilities);
    }

    [Fact]
    public async Task MissingPictureInitFoundThroughSoundPreventsNothingToPlayExclusion()
    {
        var channel = LiveHevcPlaybackTests.Kit();
        using var kit = new Kit(new() { Instead = name => name == "init_000002.mp4" ? Problem(404, "not_found") : null }, channel: channel);
        await kit.TextAsync("picture.m3u8");
        await kit.BytesAsync("seg/0.m4s");
        Assert.Equal(1, kit.Proxy.PicturesSent);
        using var head = new HttpRequestMessage(HttpMethod.Head, new Uri(kit.Address, "sound/3.m4s" + kit.Address.Query));
        using var probe = await kit.Player.SendAsync(head);
        Assert.Equal(HttpStatusCode.NotFound, probe.StatusCode);
        Assert.False(kit.Proxy.PictureDeliveryFailed);
        using var sound = await kit.GetAsync("sound/3.m4s");
        Assert.Equal(HttpStatusCode.NotFound, sound.StatusCode);
        Assert.True(kit.Proxy.PictureDeliveryFailed);
        channel.Player.OnInputFailed(kit.Proxy.Load, PlaybackRouteFailure.NothingToPlay);
        channel.Clock.Advance(2_000);
        Assert.Equal(["s1"], channel.Reads);
        Assert.NotEmpty(Assert.Single(channel.Starts).Body.ClientCapabilities);
    }

    [Fact]
    public async Task SoundAskedForFirstTakesItsPlaceFromThePictureItGoesWith()
    {
        using var kit = new Kit();
        await kit.TextAsync("sound.m3u8");
        Assert.InRange(FirstSound(await kit.BytesAsync("sound/4.m4s")), 18, 18.022);
        Assert.Contains("seg_000004.m4s", kit.Upstream.Asked);
        Assert.Equal(16, FirstPicture(await kit.BytesAsync("seg/3.m4s")), 6);
        Assert.True(kit.Proxy.Window!.ReliableSeeks);
    }

    [Theory]
    [InlineData("empty", false)]
    [InlineData("malformed", false)]
    [InlineData("truncated", false)]
    [InlineData("short samples", false)]
    [InlineData("short inherited samples", false)]
    [InlineData("outside mdat", false)]
    [InlineData("interrupted then gone", true)]
    [InlineData("interrupted then resized", true)]
    [InlineData("empty", true)]
    public async Task NothingToPlayAfterABrokenPictureRetriesTheSameHevcSession(string damage, bool goodFirst)
    {
        var picture = new LiveTvHevcStream(64, 64, 210, false).Segment(50).Picture;
        var media = picture.AsSpan().IndexOf("mdat"u8);
        if (damage == "outside mdat")
            BinaryPrimitives.WriteInt32BigEndian(picture.AsSpan(picture.AsSpan().IndexOf("trun"u8) + 12), picture.Length + 1);
        var interrupted = damage is "interrupted then gone" or "interrupted then resized";
        var attempts = 0;
        byte[] broken = damage switch
        {
            "empty" => [],
            "malformed" => [1, 2, 3],
            "outside mdat" => picture,
            "short inherited samples" => LiveMp4Reader.InheritedPicture(1_024, 2),
            "truncated" or "interrupted then gone" or "interrupted then resized" => picture[..^1],
            _ => [.. picture[..(media - 4)], .. LiveMp4Reader.Box("mdat", new byte[] { 1 })],
        };
        using var first = new LiveHlsProxy(Master, 1, new Upstream
        {
            Instead = name =>
            {
                if (name != "seg_000001.m4s") return null;
                var content = new ByteArrayContent(broken);
                if (interrupted && Interlocked.Increment(ref attempts) == 1) content.Headers.ContentLength = picture.Length;
                else if (damage == "interrupted then gone") return Problem(404, "not_found");
                return new(HttpStatusCode.OK) { Content = content };
            },
        }, Quick);
        using var retry = new LiveHlsProxy(Master, 2, new Upstream(), Quick);
        var channel = LiveHevcPlaybackTests.Kit();
        channel.CreateRelay = (_, number) => number == 1 ? first : retry;
        channel.Player.Start("a");
        channel.Clock.Flush();
        using var player = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
        var address = new Uri(channel.Screen.Current!);
        await player.GetStringAsync(address);
        if (goodFirst) await player.GetByteArrayAsync(new Uri(address, "seg/0.m4s" + address.Query));
        var delivered = await player.GetByteArrayAsync(new Uri(address, "seg/1.m4s" + address.Query));
        Assert.Equal(goodFirst ? 1 : 0, first.PicturesSent);
        Assert.True(first.PictureDeliveryFailed);
        if (interrupted)
        {
            Assert.NotEmpty(delivered);
            Assert.Equal(2, attempts);
            Assert.True(first.Window!.ReliableSeeks);
        }

        channel.Player.OnInputFailed(first.Load, PlaybackRouteFailureClassifier.FromMpvError(-16));
        channel.Clock.Advance(1_000);
        Assert.Equal(["s1"], channel.Reads);
        Assert.NotEmpty(Assert.Single(channel.Starts).Body.ClientCapabilities);
        address = new Uri(channel.Screen.Current!);
        await player.GetStringAsync(address);
        Assert.Equal(10, FirstPicture(await player.GetByteArrayAsync(new Uri(address, "seg/0.m4s" + address.Query))), 6);
        Assert.Equal(1, retry.PicturesSent);
        channel.Show();
        Assert.False(channel.Covered);
    }

    [Fact]
    public async Task ASegmentIsNamedOnlyOnceItsSoundIsThere()
    {
        using var kit = new Kit(new() { SoundListed = 4 });
        Assert.DoesNotContain("seg/4.m4s", await kit.TextAsync("picture.m3u8"));
        Assert.Equal(18, kit.Proxy.Window!.End);
        kit.Upstream.SoundListed = 6;
        for (var i = 0; i < 500 && kit.Proxy.Window!.End < 22; i++) await Task.Delay(10);
        Assert.Contains("seg/5.m4s", await kit.TextAsync("picture.m3u8"));
    }

    [Fact]
    public async Task BothPlaylistsWaitForTheFirstCompletePairWhenSoundSlidesAhead()
    {
        using var kit = new Kit(new() { Listed = 1, SoundFirst = 1 });
        for (var i = 0; i < 500 && kit.Upstream.Asked.Count(name => name == "sound.m3u8") < 2; i++) await Task.Delay(10);
        Assert.Null(kit.Proxy.Window);
        kit.Upstream.Listed = 5;
        foreach (var name in new[] { "picture", "sound" })
        {
            var text = await kit.TextAsync(name + ".m3u8");
            Assert.Contains("#EXT-X-MEDIA-SEQUENCE:1\n", text);
            Assert.DoesNotContain("/0.m4s", text);
            Assert.DoesNotContain("/5.m4s", text);
            Assert.Contains("#EXT-X-MAP", text);
            Assert.True(text.IndexOf("#EXT-X-MAP", StringComparison.Ordinal) < text.IndexOf("/1.m4s", StringComparison.Ordinal));
        }
        Assert.InRange(FirstSound(await kit.BytesAsync("sound/1.m4s")), 10, 10.022);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnknownTracksKeepTheirOwnBytesAndDisableSeeks(bool sound)
    {
        var init = sound ? "sound_init_000002.mp4" : "init_000002.mp4";
        using var kit = new Kit(new() { Instead = name => name == init ? new(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) } : null });
        await kit.TextAsync("picture.m3u8");
        Assert.Equal(kit.Upstream.Sound(3), await kit.BytesAsync("sound/3.m4s"));
        Assert.False(kit.Proxy.Window!.ReliableSeeks);
        if (sound) Assert.Equal(16, FirstPicture(await kit.BytesAsync("seg/3.m4s")), 6);
        else Assert.Equal(kit.Upstream.Picture(3), await kit.BytesAsync("seg/3.m4s"));
        Assert.Equal(10, FirstPicture(await kit.BytesAsync("seg/0.m4s")), 6);
    }

    [Fact]
    public async Task TheSoundBeginsWithTheSamePlaylistAsThePicture()
    {
        using var kit = new Kit(new() { Listed = 4 });
        Assert.Contains("seg/3.m4s", await kit.TextAsync("picture.m3u8"));
        kit.Upstream.Listed = 6;
        for (var i = 0; i < 500 && kit.Proxy.Window!.End < 22; i++) await Task.Delay(10);
        // FFmpeg counts from the end of each: a newer one would have the sound begin a segment later.
        Assert.DoesNotContain("sound/4.m4s", await kit.TextAsync("sound.m3u8"));
        Assert.Contains("sound/5.m4s", await kit.TextAsync("sound.m3u8"));
        Assert.Contains("seg/5.m4s", await kit.TextAsync("picture.m3u8"));
    }

    [Fact]
    public async Task ASoundOfAnotherKindNeedsANewPlayer()
    {
        // 44.1 kHz in the second run: FFmpeg would go on with the setup of the first.
        var other = LiveTvHevcStream.SoundInit();
        var setup = other.AsSpan().IndexOf(new byte[] { 5, 2, 0x11, 0x90 });
        (other[setup + 2], other[setup + 3]) = (0x12, 0x10);
        using var kit = new Kit(new() { Instead = name => name == "sound_init_000002.mp4" ? new(HttpStatusCode.OK) { Content = new ByteArrayContent(other) } : null });
        await kit.TextAsync("picture.m3u8");
        await kit.BytesAsync("sound/0.m4s");
        using var refused = await kit.GetAsync("sound/3.m4s");
        Assert.Equal(HttpStatusCode.NotFound, refused.StatusCode);
        Assert.Equal(LiveRelayEvent.EpochRetired, await kit.Over);
    }

    [Fact]
    public async Task ALongerDecodeLeadIsAppliedToBothFragmentsOfANewLoad()
    {
        Upstream Channel()
        {
            var channel = new Upstream();
            var picture = channel.Picture(1);
            // The thirteenth picture now needs 450 ms rather than the original 250 ms lead.
            var trun = picture.AsSpan().IndexOf("trun"u8);
            BinaryPrimitives.WriteInt32BigEndian(picture.AsSpan(trun + 28 + 12 * 16), -40_500);
            return channel;
        }
        using var first = new Kit(Channel());
        await first.TextAsync("picture.m3u8");
        var before = LiveMp4Reader.Read(await first.BytesAsync("seg/0.m4s"));
        Assert.Equal(900_000 - 22_500, before.Begins);
        Assert.Empty(await first.BytesAsync("seg/1.m4s"));
        Assert.Equal(LiveRelayEvent.EpochRetired, await first.Over);
        using var next = new Kit(Channel(), previous: first.Proxy);
        await next.TextAsync("picture.m3u8");
        var a = LiveMp4Reader.Read(await next.BytesAsync("seg/0.m4s"));
        var b = LiveMp4Reader.Read(await next.BytesAsync("seg/1.m4s"));
        Assert.Equal(900_000 - 40_500, a.Begins);
        Assert.Equal(a.Samples[^1].Decoded + 3_600, b.Begins);
        Assert.All(b.Samples, sample => Assert.True(sample.Shown >= sample.Decoded));
        Assert.False(next.Retired);
    }

    [Fact]
    public async Task ANewSoundOneSegmentFromTheEdgeNeedsOnlyOneReload()
    {
        var other = LiveTvHevcStream.SoundInit();
        var setup = other.AsSpan().IndexOf(new byte[] { 5, 2, 0x11, 0x90 });
        (other[setup + 2], other[setup + 3]) = (0x12, 0x10);
        Upstream Channel() => new() { Listed = 4, Instead = name => name == "sound_init_000002.mp4" ? new(HttpStatusCode.OK) { Content = new ByteArrayContent(other) } : null };
        using var first = new Kit(Channel());
        await first.TextAsync("index.m3u8");
        await first.BytesAsync("sound/1.m4s");
        using var refused = await first.GetAsync("sound/3.m4s");
        Assert.Equal(LiveRelayEvent.EpochRetired, await first.Over);
        using var next = new Kit(Channel(), previous: first.Proxy);
        foreach (var name in new[] { "picture", "sound" })
        {
            var text = await next.TextAsync(name + ".m3u8");
            Assert.Contains("#EXT-X-MEDIA-SEQUENCE:3\n", text);
            Assert.DoesNotContain("/2.m4s", text);
            Assert.Contains("/3.m4s", text);
        }
        Assert.Equal(10, FirstPicture(await next.BytesAsync("seg/3.m4s")), 6);
        Assert.Equal(10, FirstSound(await next.BytesAsync("sound/3.m4s")), 6);
        Assert.False(next.Retired);
    }

    [Theory]
    [InlineData("sound.m3u8", 410, "tv_epoch_retired", LiveRelayEvent.EpochRetired)]
    [InlineData("init_000001.mp4", 410, "tv_epoch_retired", LiveRelayEvent.EpochRetired)]
    [InlineData("init_000001.mp4", 410, "tv_session_ended", LiveRelayEvent.SessionGone)]
    [InlineData("sound_seg_000000.m4s", 410, "tv_session_ended", LiveRelayEvent.SessionGone)]
    public async Task AnEndIsHeardFromAnyOfItsFiles(string file, int status, string type, LiveRelayEvent expected)
    {
        using var kit = new Kit(new() { Instead = name => name == file ? Problem(status, type) : null });
        if (file != "sound.m3u8")
        {
            await kit.TextAsync("picture.m3u8");
            using var refused = await kit.GetAsync("sound/0.m4s");
            Assert.Equal(HttpStatusCode.NotFound, refused.StatusCode);
        }
        Assert.Equal(expected, await kit.Over);
    }

    [Fact]
    public async Task WhatIsGoneIsSaidToBeAndABusyServerIsAskedAgain()
    {
        var asked = 0;
        using var kit = new Kit(new()
        {
            Instead = name => name == "seg_000001.m4s" ? Problem(404, "not_found")
                : name is "init_000001.mp4" or "sound_seg_000002.m4s" && Interlocked.Increment(ref asked) % 3 != 0 ? Problem(503, "dependency_unavailable") : null,
        });
        await kit.TextAsync("picture.m3u8");
        // Neither has the segment's place on the timeline without its picture.
        foreach (var name in new[] { "sound/1.m4s", "seg/1.m4s", "seg/0.ts", "seg/9.m4s", "sound/9.m4s", "init/9.mp4", "sound/0.ts" })
        {
            using var response = await kit.GetAsync(name);
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        }
        Assert.Equal(10, FirstPicture(await kit.BytesAsync("seg/0.m4s")), 6);
        Assert.InRange(FirstSound(await kit.BytesAsync("sound/2.m4s")), 14, 14.022);
    }
}
