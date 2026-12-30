using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using SiloPlayer.Core.Services.LiveTv;
using SiloPlayer.Services.LiveTv;
using static SiloPlayer.Tests.LiveTv.LiveTsFixture;

namespace SiloPlayer.Tests.LiveTv;

public sealed class LiveDirectRelayTests
{
    private static readonly Uri Source = new("https://server.test/api/v2/tv/live/s/THE-GRANT/stream.ts");
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(10);

    private sealed class Clock : TimeProvider
    {
        private long _ms;
        public ConcurrentQueue<TimeSpan> Waits { get; } = new();
        public long OversleepMs { get; init; }
        public override long TimestampFrequency => 1000;
        public override long GetTimestamp() => Interlocked.Read(ref _ms);
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch.AddMilliseconds(GetTimestamp());
        public void Pass(long ms) => Interlocked.Add(ref _ms, ms);
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan due, TimeSpan period)
        {
            Waits.Enqueue(due);
            Pass((long)due.TotalMilliseconds + OversleepMs);
            return base.CreateTimer(callback, state, TimeSpan.Zero, period);
        }
    }

    private sealed class Server(Func<int, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public ConcurrentQueue<HttpRequestMessage> Requests { get; } = new();
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Enqueue(request);
            var answer = respond(Requests.Count);
            answer.RequestMessage = request;
            return Task.FromResult(answer);
        }
    }

    /// <summary>A body which stays open after sending these packets, like a tuner on the air.</summary>
    private sealed class Broadcast(byte[] bytes, Action? read = null, int block = 64 * 1024, bool breaks = false,
        Action? onEmpty = null) : MemoryStream(bytes)
    {
        public bool Closed { get; private set; }
        public TaskCompletionSource Drained { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            var count = await base.ReadAsync(buffer[..Math.Min(buffer.Length, block)], ct);
            if (count != 0)
            {
                read?.Invoke();
                return count;
            }
            Drained.TrySetResult();
            onEmpty?.Invoke();
            if (breaks) throw new IOException("Broadcast interrupted");
            await Task.Delay(Timeout.Infinite, ct);
            return 0;
        }
        protected override void Dispose(bool disposing)
        {
            Closed = true;
            base.Dispose(disposing);
        }
    }

    private static HttpResponseMessage Body(Stream stream) => new(HttpStatusCode.OK) { Content = new StreamContent(stream) };
    private static HttpResponseMessage Body(byte[] bytes) => Body(new MemoryStream(bytes));
    private static byte[] Sample(int count = 1, bool captions = false)
    {
        var video = new LiveTvTransportStream(96, 64, 40) { Captions = captions ? LiveTvCaptions.Rolling("At the game") : null };
        return [.. Enumerable.Range(0, count).SelectMany(i => video.Segment(126_000 + i * 90_000L, 25))];
    }

    private sealed class Kit : IAsyncDisposable
    {
        public readonly Server Server;
        public readonly LiveDirectRelay Relay;
        public readonly string Cache = Path.Combine(Path.GetTempPath(), $"silo-direct-{Guid.NewGuid():N}");
        public readonly string Url;
        public readonly HttpClient Player = new() { Timeout = Deadline };
        private readonly TaskCompletionSource<LiveRelayEvent> _over = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<LiveRelayEvent> Over => _over.Task.WaitAsync(Deadline);
        public Kit(Func<int, HttpResponseMessage> answer, double seconds = 300, TimeProvider? time = null)
        {
            Server = new(answer);
            Relay = new(Source, 7, seconds, () => Cache, new Uri("https://server.test"), Server, time);
            Relay.Raised += (_, what) =>
            {
                if (what is not (LiveRelayEvent.Advanced or LiveRelayEvent.Captions)) _over.TrySetResult(what);
            };
            Url = Relay.Start();
        }
        public async ValueTask DisposeAsync()
        {
            Relay.Stop();
            Player.Dispose();
            await Relay.Stopped.WaitAsync(Deadline);
            if (Directory.Exists(Cache))
            {
                Assert.Empty(Directory.EnumerateFileSystemEntries(Cache));
                Directory.Delete(Cache);
            }
        }
    }

    private static async Task<byte[]> ReadAsync(Stream stream, int bytes)
    {
        var buffer = new byte[bytes];
        using var until = new CancellationTokenSource(Deadline);
        await stream.ReadExactlyAsync(buffer, until.Token);
        return buffer;
    }

    [Theory]
    [InlineData(410, LiveRelayEvent.SessionGone)]
    [InlineData(404, LiveRelayEvent.DirectUnavailable)]
    [InlineData(405, LiveRelayEvent.DirectUnavailable)]
    [InlineData(501, LiveRelayEvent.DirectUnavailable)]
    public async Task ReadsTheReasonOrFallsBackAsTheStreamStatusRequires(int status, LiveRelayEvent expected)
    {
        await using var kit = new Kit(_ => new((HttpStatusCode)status));
        using var stream = await kit.Player.GetStreamAsync(kit.Url);
        Assert.Equal(expected, await kit.Over);
        Assert.Single(kit.Server.Requests);
    }

    [Fact]
    public async Task ServiceUnavailableHonorsBothKindsOfRetryAfterWithoutCountingEnds()
    {
        var clock = new Clock();
        await using var kit = new Kit(number =>
        {
            if (number == 5) return new(HttpStatusCode.Gone);
            var answer = new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            answer.Headers.RetryAfter = number % 2 == 0
                ? new RetryConditionHeaderValue(clock.GetUtcNow().AddSeconds(4))
                : new RetryConditionHeaderValue(TimeSpan.FromSeconds(3));
            return answer;
        }, time: clock);
        using var stream = await kit.Player.GetStreamAsync(kit.Url);
        Assert.Equal(LiveRelayEvent.SessionGone, await kit.Over);
        Assert.Equal([3d, 4, 3, 4], clock.Waits.Select(delay => delay.TotalSeconds));
    }

    [Fact]
    public async Task ABrokenStreamAndFailedConnectionsResumeOnTheSameTimeline()
    {
        var clock = new Clock();
        var sample = Sample();
        await using var kit = new Kit(number => number switch
        {
            1 => Body(new Broadcast(sample, breaks: true)),
            2 or 3 => throw new HttpRequestException("Connection refused"),
            4 => throw new IOException("Network unreachable"),
            _ => Body(new Broadcast(sample)),
        }, time: clock);
        using var stream = await kit.Player.GetStreamAsync(kit.Url);
        var times = Read(await ReadAsync(stream, 2 * sample.Length));
        Assert.Equal(Enumerable.Range(0, 50).Select(i => 900_000 + 3600L * i), times.Of(Video));
        Assert.Equal([500d, 1000, 2000, 2000], clock.Waits.Select(delay => delay.TotalMilliseconds));
        Assert.Equal(5, kit.Server.Requests.Count);
    }

    [Fact]
    public async Task FirstDialTimeoutRedialsBeforeGivingUp()
    {
        var clock = new Clock();
        var sample = Sample();
        await using var kit = new Kit(number =>
        {
            if (number != 1) return Body(new Broadcast(sample));
            clock.Pass(20_000);
            throw new OperationCanceledException();
        }, time: clock);
        using var stream = await kit.Player.GetStreamAsync(kit.Url);
        Assert.Equal(25, Read(await ReadAsync(stream, sample.Length)).Of(Video).Length);
        Assert.Equal(2, kit.Server.Requests.Count);
        Assert.Equal(20_500, clock.GetTimestamp());
    }

    [Theory]
    [InlineData(20_000, 0)]
    [InlineData(60_000, 0)]
    [InlineData(20_000, 3)]
    [InlineData(60_000, 3)]
    public async Task IdleTimeoutOrSleepAfterHealthyPlaybackKeepsTheTimeline(int gapMs, int failedRedials)
    {
        var clock = new Clock();
        var first = Sample(12);
        var next = Sample();
        var air = new Broadcast(first, () => clock.Pass(1000), first.Length / 12, onEmpty: () =>
        {
            clock.Pass(gapMs);
            if (gapMs == 20_000) throw new OperationCanceledException();
            throw new IOException("Socket lost during sleep");
        });
        await using var kit = new Kit(number =>
        {
            if (number == 1) return Body(air);
            if (number <= 1 + failedRedials) throw new HttpRequestException("Network not ready");
            return Body(new Broadcast(next));
        }, time: clock);
        using var stream = await kit.Player.GetStreamAsync(kit.Url);
        var times = Read(await ReadAsync(stream, first.Length + next.Length));
        Assert.Equal(Enumerable.Range(0, 325).Select(i => 900_000 + 3600L * i), times.Of(Video));
        Assert.False(kit.Over.IsCompleted);
        Assert.Equal(2 + failedRedials, kit.Server.Requests.Count);
        Assert.Equal(new[] { 500d, 1000, 2000, 2000 }.Take(1 + failedRedials), clock.Waits.Select(delay => delay.TotalMilliseconds));
        Assert.Equal(10, kit.Relay.Window!.Start, 4);
    }

    [Fact]
    public async Task GoingLiveSoonAfterRecoveryStartsAFreshRetryBudget()
    {
        await CheckLiveHandoverAsync(seconds: 60, pauseMs: 2_500);
    }

    [Fact]
    public async Task ResumingWithoutRewindDoesNotCountThePauseAsAnOutage()
    {
        await CheckLiveHandoverAsync(seconds: 0, pauseMs: 60_000);
    }

    private static async Task CheckLiveHandoverAsync(int seconds, int pauseMs)
    {
        var clock = new Clock();
        var sample = Sample();
        var recovered = new Broadcast(sample);
        await using var kit = new Kit(number => number switch
        {
            1 => Body(new Broadcast(sample, breaks: true)),
            9 => Body(recovered),
            11 => Body(new Broadcast(sample)),
            _ => throw new HttpRequestException("Connection refused"),
        }, seconds, clock);
        using var stream = await kit.Player.GetStreamAsync(kit.Url);
        await recovered.Drained.Task.WaitAsync(Deadline);
        Assert.Equal(13_500, clock.GetTimestamp());
        // Leave the recovered response open with no further progress during the pause.
        clock.Pass(pauseMs);
        using var live = await kit.Player.GetStreamAsync(kit.Relay.PlayAt(null));
        // Even if the first new dial fails, retry from the shortest backoff.
        Assert.Equal(12 * 90_000, Read(await ReadAsync(live, sample.Length)).Of(Video)[0]);
        Assert.Equal(11, kit.Server.Requests.Count);
        Assert.Equal(TimeSpan.FromMilliseconds(500), clock.Waits.Last());
        Assert.False(kit.Over.IsCompleted);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SleepDuringBackoffAllowsOneDialBeforeGivingUp(bool unavailable)
    {
        var clock = new Clock { OversleepMs = 60_000 };
        var sample = Sample();
        await using var kit = new Kit(number => number switch
        {
            1 => Body(new Broadcast(sample, breaks: true)),
            2 when unavailable => new(HttpStatusCode.ServiceUnavailable),
            _ => Body(new Broadcast(sample)),
        }, time: clock);
        using var stream = await kit.Player.GetStreamAsync(kit.Url);
        if (unavailable) Assert.Equal(LiveRelayEvent.NoPicture, await kit.Over);
        else Assert.Equal(50, Read(await ReadAsync(stream, 2 * sample.Length)).Of(Video).Length);
        Assert.Equal(60_500, clock.GetTimestamp());
        Assert.Equal(2, kit.Server.Requests.Count);
    }

    [Fact]
    public async Task RetryAfterDoesNotSpendTheConnectionFailureBudget()
    {
        var clock = new Clock();
        var sample = Sample();
        await using var kit = new Kit(number =>
        {
            if (number is 1 or 3) throw new HttpRequestException("Connection refused");
            if (number != 2) return Body(new Broadcast(sample));
            var answer = new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            answer.Headers.RetryAfter = new(TimeSpan.FromSeconds(20));
            return answer;
        }, time: clock);
        using var stream = await kit.Player.GetStreamAsync(kit.Url);
        Assert.Equal(25, Read(await ReadAsync(stream, sample.Length)).Of(Video).Length);
        Assert.Equal([0.5, 20, 2], clock.Waits.Select(delay => delay.TotalSeconds));
        Assert.Equal(4, kit.Server.Requests.Count);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(10_000)]
    [InlineData(20_000)]
    public async Task PersistentConnectionFailuresRequestHlsBeforeThePlayerWatchdog(int dialMs)
    {
        var clock = new Clock();
        await using var kit = new Kit(_ =>
        {
            clock.Pass(dialMs);
            throw new HttpRequestException("Connection refused");
        }, time: clock);
        using var stream = await kit.Player.GetStreamAsync(kit.Url);
        Assert.Equal(LiveRelayEvent.NoPicture, await kit.Over);
        Assert.InRange(clock.GetTimestamp(), 15_000, 44_999);
        if (dialMs == 0) Assert.Equal([500d, 1000, 2000], clock.Waits.Take(3).Select(delay => delay.TotalMilliseconds));
        else Assert.Equal(2, kit.Server.Requests.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RepeatedBrokenBodiesRequestHlsEvenAfterAnOpeningBurst(bool burst)
    {
        var clock = new Clock();
        var bytes = burst ? Sample() : Array.Empty<byte>();
        await using var kit = new Kit(_ => Body(new Broadcast(bytes, breaks: true)), time: clock);
        using var stream = await kit.Player.GetStreamAsync(kit.Url);
        Assert.Equal(LiveRelayEvent.NoPicture, await kit.Over);
        Assert.Equal(3, kit.Server.Requests.Count);
        Assert.Equal([500d, 1000], clock.Waits.Select(delay => delay.TotalMilliseconds));
    }

    [Theory]
    [InlineData(408)]
    [InlineData(429)]
    [InlineData(500)]
    [InlineData(502)]
    [InlineData(504)]
    public async Task TransientStatusRetriesTheSameStream(int status)
    {
        var clock = new Clock();
        var sample = Sample();
        await using var kit = new Kit(number =>
        {
            if (number == 1) return Body(sample);
            if (number == 3) return Body(new Broadcast(sample));
            var answer = new HttpResponseMessage((HttpStatusCode)status);
            if (status == 429) answer.Headers.RetryAfter = new(TimeSpan.FromSeconds(120));
            return answer;
        }, time: clock);
        using var stream = await kit.Player.GetStreamAsync(kit.Url);
        Assert.Equal(50, Read(await ReadAsync(stream, 2 * sample.Length)).Of(Video).Length);
        Assert.Equal([0.5, status == 429 ? 120 : 0.5], clock.Waits.Select(delay => delay.TotalSeconds));
        if (status == 429) Assert.Equal(120_500, kit.Relay.RetryAtMs);
        Assert.Equal(3, kit.Server.Requests.Count);
    }

    [Theory]
    [InlineData(59_999, 3)]
    [InlineData(60_001, 5)]
    public async Task ThreeEndsInARollingMinuteGiveUpOnDirect(long pause, int requests)
    {
        var clock = new Clock();
        await using var kit = new Kit(number =>
        {
            // Place the third end at the exact boundary under test, including redial waits.
            if (number == 3) clock.Pass(pause - clock.GetTimestamp());
            return Body(Array.Empty<byte>());
        }, time: clock);
        using var stream = await kit.Player.GetStreamAsync(kit.Url);
        Assert.Equal(LiveRelayEvent.NoPicture, await kit.Over);
        Assert.Equal(requests, kit.Server.Requests.Count);
    }

    [Fact]
    public async Task APlainStreamStartsWithTheFirstPacketAndAClockResetDoesNotLoseTimeOrSound()
    {
        var sample = Sample(captions: true);
        var broadcast = new Broadcast(sample, block: 127);
        await using var kit = new Kit(number => number == 1 ? Body([.. sample, 0x47, 0]) : Body(broadcast));
        Assert.DoesNotContain("THE-GRANT", kit.Url);
        using var missing = await kit.Player.GetAsync(kit.Url.Split('?')[0]);
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        using var head = await kit.Player.SendAsync(new(HttpMethod.Head, kit.Url));
        Assert.True(head.IsSuccessStatusCode);
        Assert.Empty(kit.Server.Requests);
        using var request = new HttpRequestMessage(HttpMethod.Get, kit.Url);
        request.Headers.Range = new(200, null);
        using var response = await kit.Player.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
        Assert.Null(response.Content.Headers.ContentLength);
        using var player = await response.Content.ReadAsStreamAsync();
        var bytes = await ReadAsync(player, 2 * sample.Length);
        var times = Read(bytes);
        Assert.Equal(Enumerable.Range(0, 50).Select(i => 900_000 + 3600L * i), times.Of(Video));
        Assert.Equal(900_000, times.Of(Audio)[0]);
        Assert.Equal(855_000, times.Clocks[0].Ticks);
        Assert.True(kit.Relay.HasCaptions);
        Assert.Equal(2, kit.Server.Requests.Count);
        Assert.All(kit.Server.Requests, asked =>
        {
            Assert.Equal(HttpMethod.Get, asked.Method);
            Assert.Equal(Source, asked.RequestUri);
            Assert.Null(asked.Headers.Range);
            Assert.Null(asked.Headers.Authorization);
            Assert.False(asked.Headers.Contains("Cookie"));
        });
        Assert.Equal(12, kit.Relay.Window!.End, 4);
        Assert.True(kit.Relay.PicturesSent > 0);
    }

    [Theory]
    [InlineData(12, 0x02)]
    [InlineData(17, 0x81)]
    public async Task AChangeOfFirstVideoOrAudioCodecRequiresANewDecoder(int index, byte codec)
    {
        var sample = Sample();
        var changed = sample.ToArray();
        changed[188 + 5 + index] = codec;
        await using var kit = new Kit(number => Body(number == 1 ? sample : changed));
        using var stream = await kit.Player.GetStreamAsync(kit.Url);
        Assert.Equal(LiveRelayEvent.EpochRetired, await kit.Over);
        Assert.Equal(2, kit.Server.Requests.Count);
    }

    [Fact]
    public async Task PausedForAMinuteStillReadsAndRewindOpensNoNewUpstreamButLiveDoes()
    {
        var clock = new Clock();
        var air = new Broadcast(Sample(68), () => clock.Pass(1000), 16 * 1024);
        var next = new Broadcast(Sample(3));
        var overlapped = false;
        await using var kit = new Kit(number =>
        {
            if (number == 1) return Body(air);
            overlapped |= !air.Closed;
            return Body(next);
        }, seconds: 60, time: clock);
        using var first = await kit.Player.GetStreamAsync(kit.Url);
        // The viewer takes no more bytes from the local response.
        await air.Drained.Task.WaitAsync(Deadline);
        Assert.True(clock.GetTimestamp() >= 60_000);
        Assert.Single(kit.Server.Requests);
        Assert.False(kit.Relay.HasCaptions);
        var window = Assert.IsType<LiveWindow>(kit.Relay.Window);
        Assert.Equal(78, window.End, 4);
        Assert.Equal(18, window.Start, 4);
        Assert.InRange(Directory.EnumerateFiles(kit.Cache).Count(), 59, 60);
        using var back = await kit.Player.GetStreamAsync(kit.Relay.PlayAt(38.5));
        var open = Read(await ReadAsync(back, 188 * 3));
        Assert.Equal(38 * 90_000, open.Of(Video)[0]);
        Assert.Single(kit.Server.Requests);
        using var live = await kit.Player.GetStreamAsync(kit.Relay.PlayAt(null));
        await next.Drained.Task.WaitAsync(Deadline);
        Assert.False(overlapped);
        Assert.Equal(2, kit.Server.Requests.Count);
        Assert.Equal(78 * 90_000, Read(await ReadAsync(live, 188 * 3)).Of(Video)[0]);
        kit.Relay.Stop();
        await kit.Relay.Stopped.WaitAsync(Deadline);
        Assert.True(next.Closed);
        Assert.Empty(Directory.EnumerateFiles(kit.Cache));
    }

    [Fact]
    public void BroadcastProgramChoosesTheFirstPictureAndSoundAndReads608FromMpeg2()
    {
        var source = new LiveTvTransportStream(96, 64, 30) { Captions = LiveTvCaptions.Rolling("Weather report") };
        var transport = new LiveDirectTransport(900_000);
        var sample = source.Broadcast(900_000);
        var cuts = transport.Scan(sample);
        Assert.Equal(new LiveDirectFormat(2, 0x81), transport.Format);
        Assert.True(transport.HasCaptions);
        Assert.Equal(10, Assert.Single(cuts).Seconds);
        Assert.Equal(11, transport.End, 5);
        Assert.Equal(25, Read(sample).Of(Video).Length);
    }

    [Fact]
    public void PrivateDescriptorsAreClassifiedLikeTheServerDuringARedial()
    {
        var transport = new LiveDirectTransport(90_000);
        var video = new LiveTvTransportStream(96, 64, 30);
        transport.Scan(video.Segment(90_000, 1)[..188]);
        transport.Scan(Packet(4096, true, [0, 0x02, 0xb0, 0x1f, 0, 1, 0xc1, 0, 0, 0xe1, 0, 0xf0, 0,
            6, 0xe1, 0, 0xf0, 6, 5, 4, .. "HEVC"u8,
            6, 0xe1, 1, 0xf0, 2, 0x7c, 0, 0, 0, 0, 0]));
        Assert.Equal(new LiveDirectFormat(0x24, 0x0f), transport.Format);
        Assert.Single(transport.Scan(Packet(VideoPid, true, Pes(Video, 90_000))));
    }

    [Fact]
    public void SplitProgramMapIgnoresDvbSubtitlesAndChoosesOnlyTheFirstAudioCodec()
    {
        const long wrap = 1L << 33;
        var video = new LiveTvTransportStream(96, 64, 30);
        var transport = new LiveDirectTransport(wrap - 3600);
        var pat = video.Segment(90_000, 1)[..188];
        // DVB subtitles, H.264, private AC-3 and AAC, in that order.
        byte[] pmt = [0x02, 0xb0, 0x23, 0, 1, 0xc1, 0, 0, 0xe1, 0, 0xf0, 0,
            0x06, 0xe1, 3, 0xf0, 0, 0x1b, 0xe1, 0, 0xf0, 0,
            0x06, 0xe1, 1, 0xf0, 2, 0x6a, 0, 0x0f, 0xe1, 2, 0xf0, 0, 0, 0, 0, 0];
        transport.Scan(pat);
        transport.Scan(Packet(4096, true, [0, .. pmt[..14]]));
        Assert.Null(transport.Format);
        transport.Scan(Packet(4096, false, pmt[14..]));
        Assert.Equal(new LiveDirectFormat(0x1b, 0x81), transport.Format);
        var first = transport.Scan(Packet(VideoPid, true, Pes(Video, wrap - 3600)));
        Assert.Equal(188 * 3, Assert.Single(first).Tables.Length);
        transport.Scan(Packet(VideoPid, true, Pes(Video, 0)));
        Assert.Equal(wrap + 3600, transport.EndTicks);
        // IDR without the optional random_access_indicator.
        var idr = Packet(VideoPid, true, [.. Pes(Video, 90_000, size: 0), 0, 0, 1, 0x65]);
        Assert.Single(transport.Scan(idr));
    }

    [Theory]
    [InlineData(0x1b, 0x67, 0x41, 0x65)]
    [InlineData(0x24, 0x40, 0x02, 0x26)]
    public void OnlyIndependentPicturesCommitTheOriginalPesAcrossBatches(byte codec, byte parameter, byte dependent, byte independent)
    {
        var directory = Directory.CreateTempSubdirectory("silo-cuts-");
        try
        {
            var transport = new LiveDirectTransport(900_000);
            using var store = new LiveDirectRewind(directory.FullName);
            long offset = 0;
            void Add(byte[] batch, int cuts)
            {
                var found = transport.Scan(batch);
                Assert.Equal(cuts, found.Count);
                store.Append(offset, batch, found, transport.End, 60);
                offset += batch.Length;
            }
            var tables = Sample()[..376];
            tables[188 + 5 + 12] = codec;
            Add([.. tables, .. Packet(VideoPid, true, Pes(Video, 900_000))], 1);
            Add(Packet(VideoPid, true, [.. Pes(Video, 990_000, size: 0), 0, 0, 1, parameter, 1, 0, 0, 1, dependent, 1]), 0);
            var boundary = offset;
            var pes = Packet(VideoPid, true, [.. Pes(Video, 1_080_000), 0, 0]);
            Add(pes, 0);
            Add(Packet(VideoPid, false, [1, parameter, 1, 0, 0]), 0);
            Add(Packet(VideoPid, false, [1, independent, 1]), 1);
            Add(Packet(VideoPid, true, [.. Pes(Video, 1_170_000), 0, 0, 1, independent, 1]), 1);
            Assert.Equal(3, store.Count);
            Assert.Equal(10, store.Start);
            var saved = store.At(12)!.Value;
            Assert.Equal(boundary, saved.Offset);
            Assert.Equal(tables, saved.Tables);
            var first = new byte[188];
            Assert.Equal(first.Length, store.Read(saved.Offset, first));
            Assert.Equal(pes, first);
            Assert.Equal(store.Bytes, store.LengthOnDisk);
        }
        finally { directory.Delete(true); }
    }

    [Theory]
    [InlineData(0xb8, true)]  // I (2)
    [InlineData(0x88, true)]  // I (7)
    [InlineData(0xc0, false)] // P
    [InlineData(0xa0, false)] // B
    public void H264RecoveryPointWithoutAnIndicatorNeedsAnIntraPicture(byte slice, bool independent)
    {
        var transport = new LiveDirectTransport(900_000);
        Assert.Single(transport.Scan([.. Sample()[..376], .. Packet(VideoPid, true, Pes(Video, 900_000))]));
        // SPS, PPS, recovery-point SEI, then a non-IDR slice split just after its NAL header.
        Assert.Empty(transport.Scan(Packet(VideoPid, true, [.. Pes(Video, 990_000, size: 0),
            0, 0, 1, 0x67, 0x42, 0, 0, 1, 0x68, 0xce, 0, 0, 1, 6, 6, 1, 0xc4, 0x80, 0, 0, 1, 0x41])));
        var cuts = transport.Scan(Packet(VideoPid, false, [slice, 0x80]));
        if (independent) Assert.Equal(-188, Assert.Single(cuts).Offset);
        else Assert.Empty(cuts);
        // The next PES cannot borrow the preceding parameter sets.
        Assert.Empty(transport.Scan(Packet(VideoPid, true, [.. Pes(Video, 1_080_000, size: 0), 0, 0, 1, 0x41, 0xb8])));
    }

    [Fact]
    public async Task ConsecutiveBurstsKeepTheOutstandingLeadUntilAnExplicitLiveHandover()
    {
        var clock = new Clock();
        var sample = Sample(8);
        var second = new Broadcast(sample);
        var live = new Broadcast(sample);
        await using var kit = new Kit(number => number == 1 ? Body(sample) : Body(number == 2 ? second : live), seconds: 0, time: clock);
        using var stream = await kit.Player.GetStreamAsync(kit.Url);
        var times = Read(await ReadAsync(stream, 2 * sample.Length));
        Assert.Equal(Enumerable.Range(0, 400).Select(i => 900_000 + 3600L * i), times.Of(Video));
        Assert.Equal(2, kit.Server.Requests.Count);
        Assert.Equal(15.5, kit.Relay.Window!.HoldBack!.Value, 4);
        Assert.Equal(10.5, kit.Relay.Window.Start, 4);
        using var fresh = await kit.Player.GetStreamAsync(kit.Relay.PlayAt(null));
        await live.Drained.Task.WaitAsync(Deadline);
        Assert.Equal(8, kit.Relay.Window!.HoldBack!.Value, 4);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(60)]
    public async Task SlowReaderGetsEveryPacketOfABurstLargerThanTheQueue(int seconds)
    {
        var video = new LiveTvTransportStream(96, 64, 40);
        var start = video.Segment(900_000, 25);
        var padding = Packet(0x1fff, false, new byte[184]);
        var bytes = new byte[start.Length + 60_000 * padding.Length];
        start.CopyTo(bytes, 0);
        for (var at = start.Length; at < bytes.Length; at += padding.Length) padding.CopyTo(bytes, at);
        var burst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var blocks = 0;
        var source = new Broadcast(bytes, () => { if (++blocks == 65) burst.TrySetResult(); });
        await using var kit = new Kit(_ => Body(source), seconds);
        using var stream = await kit.Player.GetStreamAsync(kit.Url);
        // Take nothing until the source has sent more than 4 MiB in 64 KiB reads.
        await burst.Task.WaitAsync(Deadline);
        var actual = await ReadAsync(stream, bytes.Length);
        Assert.True(bytes.AsSpan().SequenceEqual(actual));
        Assert.Single(kit.Server.Requests);
        if (seconds == 0) Assert.False(Directory.Exists(kit.Cache));
    }

    [Fact]
    public async Task NoWindowCreatesNoCacheEvenWithAnEntireBurst()
    {
        var source = new Broadcast(Sample(8));
        await using var kit = new Kit(_ => Body(source), seconds: 0);
        using var stream = await kit.Player.GetStreamAsync(kit.Url);
        await source.Drained.Task.WaitAsync(Deadline);
        Assert.False(Directory.Exists(kit.Cache));
        Assert.Equal(8, kit.Relay.Window!.HoldBack!.Value, 0);
        Assert.Equal(10, kit.Relay.Window.Start, 0);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RevokingRewindDoesNotWaitForAnotherPacket(bool restored)
    {
        var source = new Broadcast(Sample(8));
        await using var kit = new Kit(_ => Body(source));
        using var stream = await kit.Player.GetStreamAsync(kit.Url);
        await source.Drained.Task.WaitAsync(Deadline);
        Assert.NotEmpty(Directory.EnumerateFiles(kit.Cache));
        kit.Relay.SetWindow(0);
        if (restored) kit.Relay.SetWindow(300); // A fresh allowance cannot bring back any of the revoked pictures.
        using var until = new CancellationTokenSource(Deadline);
        while (Directory.EnumerateFiles(kit.Cache).Any()) await Task.Delay(10, until.Token);
        Assert.False(source.Closed);
    }

    [Fact]
    public void TheStoreHasAbsoluteByteAndTimeLimitsAndCannotFillTheLastSpaceOnDisk()
    {
        var directory = Directory.CreateTempSubdirectory("silo-direct-");
        try
        {
            var space = long.MaxValue;
            using var store = new LiveDirectRewind(directory.FullName, 1000, () => space);
            byte[] bytes = new byte[400];
            void Add(int i) => store.Append(i * 400, bytes, [new LiveDirectCut(0, i, [])], i + 1, 60);
            for (var i = 0; i < 10; i++)
            {
                Add(i);
                Assert.InRange(store.Bytes, 400, 1000);
                Assert.Equal(store.Bytes, store.LengthOnDisk);
                Assert.Equal(store.Count, directory.GetFiles().Length);
                Assert.Equal(400, store.Read(i * 400, bytes));
            }
            Assert.Equal(8, store.Start);
            store.Trim(10, 1);
            Assert.Equal(1, store.Count);
            Assert.Equal(400, store.Bytes);
            space = 5_000_000;
            Add(10);
            Assert.Equal(0, store.Bytes);
            Assert.Empty(directory.GetFiles());
            space = long.MaxValue;
            Add(11);
            Assert.Single(directory.GetFiles());
            store.Trim(12, 0);
            Assert.Empty(directory.GetFiles());
        }
        finally { directory.Delete(true); }
    }

    [Fact]
    public void StartupAndExitRemoveOnlyAbandonedRewindFiles()
    {
        var directory = Directory.CreateTempSubdirectory("silo-direct-");
        try
        {
            var abandoned = Path.Combine(directory.FullName, Guid.NewGuid().ToString("N") + ".ts");
            var another = Path.Combine(directory.FullName, "movie.ts");
            File.WriteAllBytes(abandoned, [1]);
            File.WriteAllBytes(another, [2]);
            using (var active = new LiveDirectRewind(directory.FullName))
            {
                active.Append(0, [1], [new LiveDirectCut(0, 10, [])], 11, 300);
                LiveDirectRewind.Clear(directory.FullName);
                Assert.False(File.Exists(abandoned));
                Assert.True(File.Exists(another));
                Assert.Equal(2, directory.GetFiles().Length);
            }
            Assert.Equal(another, Assert.Single(directory.GetFiles()).FullName);
            LiveDirectRewind.Clear(directory.FullName);
            Assert.True(File.Exists(another));
        }
        finally { directory.Delete(true); }
    }
}
