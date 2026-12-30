using System.Net;
using System.Text;
using System.Text.Json;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.LiveTv;
using SiloPlayer.Core.Models.Playback;
using SiloPlayer.Core.Services.LiveTv;

namespace SiloPlayer.Tests.LiveTv;

/// <summary>The test's own clock, for what waits by a <see cref="TimeProvider"/>.</summary>
internal sealed class LiveClockTime(FakeLiveClock clock) : TimeProvider
{
    public override long TimestampFrequency => 1_000;
    public override long GetTimestamp() => clock.NowMs;
    public override DateTimeOffset GetUtcNow() => DateTimeOffset.FromUnixTimeMilliseconds(clock.NowMs);
    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        => new Wait(dueTime == Timeout.InfiniteTimeSpan ? null : clock.After(dueTime.TotalMilliseconds, () => callback(state)));

    private sealed class Wait(IDisposable? timer) : ITimer
    {
        public bool Change(TimeSpan dueTime, TimeSpan period) => throw new NotSupportedException();
        public void Dispose() => timer?.Dispose();
        public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
    }
}

/// <summary>What is said to play when a channel is started (the WebUI's liveHevc.test.ts).</summary>
public sealed class LiveHevcCapabilitiesTests
{
    private readonly FakeLiveClock _clock = new();
    private const string All = """{"video_codecs":["hevc"],"dynamic_ranges":["hdr10","hlg"],"max_width":3840,"max_height":2160}""";

    private LiveHevcCapabilities Of(Func<Task<bool>>? takes = null, Func<Task<int?>>? limit = null)
        => new(takes ?? (() => Task.FromResult(true)), limit ?? (() => Task.FromResult<int?>(null)), new LiveClockTime(_clock));

    private static string Said(Task<IReadOnlyDictionary<string, object?>> answer)
    {
        Assert.True(answer.IsCompletedSuccessfully);
        return JsonSerializer.Serialize(answer.Result);
    }

    [Fact]
    public void IsHevcUpTo4KWithBothKindsOfHdrAndTheViewersLimitInBitsASecond()
    {
        Assert.Equal(All, Said(Of().ForStartAsync("a")));
        Assert.Equal(All[..^1] + ""","max_bitrate":4000000}""", Said(Of(limit: () => Task.FromResult<int?>(4_000)).ForStartAsync("a")));
    }

    [Fact]
    public void IsNothingForAServerThatDoesNotTakeItOrCannotBeAskedAndItsLimitIsNotReadThen()
    {
        var reads = 0;
        var older = Of(() => Task.FromResult(false), () => { reads++; return Task.FromResult<int?>(null); });
        older.Prepare();
        Assert.Equal("{}", Said(older.ForStartAsync("a")));
        Assert.Equal(0, reads);
        Assert.Equal("{}", Said(Of(() => Task.FromException<bool>(Problems.Dropped())).ForStartAsync("a")));
        Assert.Equal("{}", Said(Of(limit: () => throw new InvalidOperationException()).ForStartAsync("a")));
    }

    [Fact]
    public void WaitsForTheViewersLimitAndLeavesHevcOutWhenItDoesNotCome()
    {
        // What goes on after an answer goes on within it: the class made its clock before xUnit set a context of its own.
        SynchronizationContext.SetSynchronizationContext(null);
        var limit = new TaskCompletionSource<int?>();
        var capabilities = Of(limit: () => limit.Task);
        var late = capabilities.ForStartAsync("a");
        _clock.Advance(1_500);
        Assert.False(late.IsCompleted);
        limit.SetResult(2_000);
        Assert.Contains("\"max_bitrate\":2000000", Said(late));

        limit = new();
        var never = capabilities.ForStartAsync("a");
        _clock.Advance(1_999);
        Assert.False(never.IsCompleted);
        _clock.Advance(1);
        Assert.Equal("{}", Said(never));
    }

    [Fact]
    public void LeavesHevcOutForTheChannelItFailedOnAndForNoOther()
    {
        var capabilities = Of();
        capabilities.HevcFailed("failed");
        _clock.Advance(24 * 3_600_000d);
        Assert.Equal("{}", Said(capabilities.ForStartAsync("failed")));
        Assert.Equal(All, Said(capabilities.ForStartAsync("other")));
    }

    private sealed class Settings : HttpMessageHandler
    {
        public List<string> Asked { get; } = [];
        public string Capability { get; set; } = "\"live_hevc\":true";
        public int Status { get; set; } = 200;
        public int ProbeStatus { get; set; } = 200;
        public bool Unlimited { get; set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.PathAndQuery;
            lock (Asked) Asked.Add(path);
            var (status, body) = path.Contains("tv/capabilities") ? (200, $$"""{"state":"available","allowed":true,"supported_modes":["live"],{{Capability}}}""")
                : path.Contains("settings/contract/capabilities") ? (ProbeStatus, """{"api_version":1,"manifest_revision":30,"supports_batched_effective":true}""")
                : path.Contains("values/effective") && path.Contains("cellular_max_bitrate_kbps") ? (Status, """{"items":[{"key":"playback.cellular_max_bitrate_kbps","value":4000,"source":"profile"}]}""")
                : path.Contains("values/effective") && Unlimited ? (Status, """{"items":[{"key":"playback.max_bitrate_kbps","value":null,"source":"profile"}]}""")
                : path.Contains("values/effective") ? (Status, """{"items":[{"key":"playback.preferred_quality","value":"720p","source":"profile"},{"key":"playback.max_bitrate_kbps","value":25000,"source":"profile"}]}""")
                : (404, "{}");
            return Task.FromResult(new HttpResponseMessage((HttpStatusCode)status) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
        }
    }

    [Theory]
    [InlineData("\"live_hevc\":true", true)]
    [InlineData("\"live_hevc\":false", false)]
    [InlineData("\"an_older_server\":1", false)]
    public async Task TheAppsOwnAsksTheCapabilityAndTheProfilesLimit(string capability, bool takes)
    {
        var server = new Settings { Capability = capability };
        var client = new SiloApiClient(new HttpClient(server));
        client.SetBaseUrl("https://fixture.invalid");
        client.SetProfile("profile-1");
        var own = LiveHevcCapabilities.For(client, new TvPlaybackGate(client, new TvPlaybackApi(client)), static () => false);
        own.Prepare();
        var said = JsonSerializer.Serialize(await own.ForStartAsync("a"));
        // The picture's quality is no limit of a live stream; the bitrate is.
        Assert.Equal(takes ? All[..^1] + ""","max_bitrate":25000000}""" : "{}", said);
        // Read once for the tune and its start.
        Assert.Equal(takes ? 1 : 0, server.Asked.Count(path => path.Contains("values/effective")));
        Assert.Single(server.Asked, path => path.Contains("tv/capabilities"));
    }

    [Fact]
    public async Task DirectComesWithTheServersPermissionAndWithoutABitrateLimitOnly()
    {
        var server = new Settings { Capability = "\"live_hevc\":true,\"live_direct\":true,\"live_quick_start\":true", Unlimited = true };
        using var http = new HttpClient(server);
        var client = new SiloApiClient(http);
        client.SetBaseUrl("https://fixture.invalid");
        client.SetProfile("profile-1");
        var gate = new TvPlaybackGate(client, new TvPlaybackApi(client));
        var forms = LiveHevcCapabilities.For(client, gate, static () => false);
        var all = await forms.ForStartAsync("a");
        Assert.True(forms.HoldsReads);
        Assert.True(forms.SupportsDirect);
        Assert.Contains("direct", all.Keys);
        Assert.DoesNotContain("quick_start", all.Keys);
        Assert.Equal(All, JsonSerializer.Serialize(await forms.ForStartAsync("a", allowDirect: false)));
        forms.HevcFailed("a");
        var retry = await forms.ForStartAsync("a");
        Assert.DoesNotContain("video_codecs", retry.Keys);
        var direct = Assert.IsType<Dictionary<string, object?>>(retry["direct"]);
        Assert.Equal(["h264", "mpeg2video"], Assert.IsType<string[]>(direct["video_codecs"]));
        Assert.DoesNotContain("dynamic_ranges", direct.Keys);
        Assert.Contains("video_codecs", (await forms.ForStartAsync("b")).Keys);
        var limited = LiveHevcCapabilities.For(client, gate, static () => true);
        var capped = await limited.ForStartAsync("a");
        Assert.Contains("max_bitrate", capped.Keys);
        Assert.DoesNotContain("direct", capped.Keys);
        server.Capability = "\"live_hevc\":true";
        forms.Invalidate();
        Assert.Equal(All, JsonSerializer.Serialize(await forms.ForStartAsync("b")));
        Assert.False(forms.HoldsReads);
        Assert.Equal(2, server.Asked.Count(path => path.Contains("tv/capabilities")));
    }

    [Fact]
    public async Task AChangeOfConnectionChangesTheLimitEvenDuringTheCacheLifetime()
    {
        var server = new Settings { Unlimited = true };
        var client = new SiloApiClient(new HttpClient(server));
        client.SetBaseUrl("https://fixture.invalid");
        client.SetProfile("profile-1");
        var metered = false;
        var limit = new LiveBitrateLimit(client, () => metered, new LiveClockTime(_clock));
        Assert.Null(await limit.ReadAsync());
        metered = true;
        Assert.Equal(4_000, await limit.ReadAsync());
        metered = false;
        Assert.Null(await limit.ReadAsync());
    }

    [Fact]
    public async Task AFailedMeteredProbeDoesNotPermitUnrestrictedHevc()
    {
        var server = new Settings { Unlimited = true, ProbeStatus = 500 };
        var client = new SiloApiClient(new HttpClient(server));
        client.SetBaseUrl("https://fixture.invalid");
        client.SetProfile("profile-1");
        var own = LiveHevcCapabilities.For(client, new TvPlaybackGate(client, new TvPlaybackApi(client)), static () => true);
        Assert.Empty(await own.ForStartAsync("a"));
        Assert.DoesNotContain(server.Asked, path => path.Contains("values/effective"));
    }

    [Fact]
    public async Task ALimitThatCouldNotBeReadIsReadAgainAndAnotherProfileHasItsOwn()
    {
        var server = new Settings { Status = 400 };
        var client = new SiloApiClient(new HttpClient(server));
        client.SetBaseUrl("https://fixture.invalid");
        client.SetProfile("profile-1");
        var limit = new LiveBitrateLimit(client, static () => false, new LiveClockTime(_clock));
        await Assert.ThrowsAsync<ApiException>(limit.ReadAsync);
        server.Status = 200;
        Assert.Equal(25_000, await limit.ReadAsync());
        Assert.Equal(25_000, await limit.ReadAsync());
        Assert.Equal(2, server.Asked.Count);
        client.SetProfile("profile-2");
        await limit.ReadAsync();
        Assert.Equal(3, server.Asked.Count);
        _clock.Advance(15_000);
        await limit.ReadAsync();
        Assert.Equal(4, server.Asked.Count);
    }
}

/// <summary>A channel that can come in two forms, through the session controller (the WebUI's liveSession.hevc.test.ts).</summary>
public sealed class LiveHevcSessionTests
{
    /// <summary>A player that takes HEVC on one channel, and a server whose answers can be changed under the running session.</summary>
    private sealed class HevcKit
    {
        public LiveKit Kit { get; }
        public FakeLiveClock Clock => Kit.Clock;
        public LiveSessionController Controller => Kit.Controller;
        /// <summary>When each start was asked for in seconds, and as what.</summary>
        public List<string> Asked { get; } = [];
        public Func<bool, TvPlaySession> Answers { get; set; }
        public Func<Task<int?>> Limit { get; set; } = () => Task.FromResult<int?>(null);
        public bool Takes { get; set; } = true;
        private LiveKit? _kit;

        public HevcKit(Func<bool, TvPlaySession>? answers = null, Func<Task<int?>>? limit = null)
        {
            Answers = answers ?? Gives;
            if (limit != null) Limit = limit;
            // The kit makes the clock its capabilities run on.
            TimeProvider time = new Later(() => new LiveClockTime(_kit!.Clock));
            _kit = Kit = new LiveKit(new LiveHevcCapabilities(() => Task.FromResult(Takes), () => Limit(), time));
            Kit.OnStart = (channel, body, _) =>
            {
                var hevc = body.ClientCapabilities.ContainsKey("video_codecs");
                Asked.Add($"{Math.Round((Clock.NowMs - FakeLiveClock.T0) / 1000d)} {(hevc ? "hevc" : "h264")}");
                return Task.FromResult(Answers(hevc) with { Id = $"session-{Kit.Starts.Count}", ChannelId = channel });
            };
            Kit.OnRead = Kit.OnBeat = id => Task.FromResult(Gives(true) with { Id = id });
            Controller.Watch("ch-a");
            Clock.Flush();
        }

        public static TvPlaySession Gives(bool hevc) => LiveKit.Session("session") with { Playback = Form(hevc) };
        private static JsonElement Form(bool hevc) => JsonDocument.Parse($$$"""{"video":{"codec":"{{{(hevc ? "hevc" : "h264")}}}"}}""").RootElement;

        private sealed class Later(Func<TimeProvider> made) : TimeProvider
        {
            public override long TimestampFrequency => 1_000;
            public override long GetTimestamp() => made().GetTimestamp();
            public override DateTimeOffset GetUtcNow() => made().GetUtcNow();
            public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) => made().CreateTimer(callback, state, dueTime, period);
        }
    }

    private static ApiException Resting(double seconds) => Problems.Of(503, "dependency_unavailable", retryAfter: seconds);

    [Fact]
    public void ARepeatOfTheStartSaysTheSame()
    {
        var limits = 0;
        var kit = new HevcKit(limit: () => Task.FromResult<int?>(++limits));
        kit.Controller.Leave();
        var first = true;
        var starts = kit.Kit.OnStart;
        kit.Kit.OnStart = (channel, body, ct) =>
        {
            if (!first) return starts(channel, body, ct);
            first = false;
            throw Problems.Dropped();
        };
        kit.Controller.Watch("ch-b");
        kit.Clock.Advance(2_000);
        var bodies = kit.Kit.Starts.TakeLast(2).Select(start => JsonSerializer.Serialize(start.Body)).ToArray();
        Assert.Equal(bodies[0], bodies[1]);
        Assert.Equal(2, limits);
    }

    [Fact]
    public void StartsOnceMoreWithoutHevcWhenItCannotBeShownInPlaceOfTheSessionThatFailed()
    {
        var kit = new HevcKit();
        kit.Controller.PlayerFailed(noPicture: true);
        Assert.IsType<LiveStarting>(kit.Controller.State);
        kit.Clock.Flush();
        Assert.Equal(["0 hevc", "0 h264"], kit.Asked);
        Assert.Equal((0, "session-1"), (kit.Kit.Starts[1].Body.ClientCapabilities.Count, kit.Kit.Starts[1].Body.ReplaceSessionId));
        Assert.False(kit.Kit.Playing.Session.IsHevc);
        // The same failure on H.264 is the session's to look into, as before.
        kit.Controller.PlayerFailed(noPicture: true);
        Assert.IsType<LiveRecovering>(kit.Controller.State);
        kit.Clock.Advance(5_000);
        Assert.Equal(2, kit.Asked.Count);
    }

    [Fact]
    public void IsGivenOnTheViewersNextTryWhenItFailedHereAndTheServerWontConvert()
    {
        var kit = new HevcKit { Answers = hevc => hevc ? HevcKit.Gives(true) : throw Problems.Limit("conversion_off") };
        kit.Controller.PlayerFailed(noPicture: true);
        kit.Clock.Advance(10 * 60_000);
        // Not by itself: it would fail again.
        Assert.Equal(["0 hevc", "0 h264"], kit.Asked);
        Assert.Equal(new LiveRefusal(LiveRefusalKind.StreamLimit, LiveStreamLimit.ConversionOff, Again: true), kit.Kit.Refused.Refusal);
        Assert.True(LiveRefusalText.For(kit.Kit.Refused.Refusal).Retry);
        Assert.Contains("session-1", kit.Kit.Stops);
        kit.Controller.Retry();
        kit.Clock.Flush();
        Assert.True(kit.Kit.Playing.Session.IsHevc);
    }

    [Fact]
    public void StaysLeftOutAfterItFailedHereWhenOnlyAPlaceToConvertIsMissing()
    {
        var kit = new HevcKit { Answers = hevc => hevc ? HevcKit.Gives(true) : throw Problems.Limit("conversion_limit") };
        kit.Controller.PlayerFailed(noPicture: true);
        kit.Clock.Flush();
        _ = kit.Kit.Refused;
        kit.Answers = HevcKit.Gives;
        kit.Controller.Retry();
        kit.Clock.Flush();
        Assert.Equal(["0 hevc", "0 h264", "0 h264"], kit.Asked);
    }

    [Fact]
    public void KeepsHevcWhenItWasTheConnectionThatFailed()
    {
        var kit = new HevcKit();
        kit.Controller.PlayerFailed();
        kit.Clock.Advance(5_000);
        Assert.Equal("session-1", kit.Kit.Playing.Session.Id);
        Assert.Single(kit.Asked);
    }

    [Fact]
    public void IsAskedForAsH264WhileTheServerLetsItRestAndAsHevcAgainAfter()
    {
        var kit = new HevcKit(hevc => hevc ? throw Resting(30) : HevcKit.Gives(false));
        Assert.Equal(["0 hevc", "0 h264"], kit.Asked);
        Assert.False(kit.Kit.Playing.Session.IsHevc);
        Assert.Empty(kit.Kit.Seen.OfType<LiveRefused>());
        kit.Answers = HevcKit.Gives;
        foreach (var wait in new[] { 20_000, 10_000 })
        {
            kit.Controller.Leave();
            kit.Clock.Advance(wait);
            kit.Controller.Watch("ch-a");
            kit.Clock.Flush();
        }
        Assert.Equal(["20 h264", "30 hevc"], kit.Asked.Skip(2));
    }

    [Fact]
    public void GoesOnAsH264WhenTheServerGivesTheHevcUpAsItStartsOrWhileItPlays()
    {
        var kit = new HevcKit(hevc => hevc ? LiveKit.Session("s", "starting") : HevcKit.Gives(false));
        kit.Kit.OnRead = id =>
        {
            kit.Answers = hevc => hevc ? throw Resting(30) : HevcKit.Gives(false);
            return Task.FromResult(LiveKit.Session(id, "ended", "ingest_ended"));
        };
        kit.Clock.Advance(2_000);
        Assert.Equal(["0 hevc", "1 h264"], kit.Asked);
        Assert.False(kit.Kit.Playing.Session.IsHevc);

        kit = new HevcKit();
        kit.Answers = hevc => hevc ? throw Resting(60) : HevcKit.Gives(false);
        kit.Controller.SessionEnded("session-1", "ingest_ended");
        kit.Clock.Flush();
        Assert.Equal(["0 hevc", "0 hevc", "0 h264"], kit.Asked);
        Assert.False(kit.Kit.Playing.Session.IsHevc);
    }

    [Fact]
    public void WaitsForTheHevcWhenTheServerWontConvertWithATryForTheViewerAndNotForEver()
    {
        var rest = 15d;
        var kit = new HevcKit();
        // As the server does it: each failure rests twice as long as the one before, up to ten minutes.
        kit.Answers = hevc => throw (hevc ? Resting(rest = Math.Min(600, rest * 2)) : Problems.Limit("conversion_off"));
        kit.Controller.SessionEnded("session-1", "ingest_ended");
        kit.Clock.Flush();
        Assert.True(kit.Kit.Refused.Refusal is { Kind: LiveRefusalKind.Unavailable, Again: true });
        kit.Clock.Advance(100_000);
        Assert.Equal(["0 hevc", "0 hevc", "0 h264", "30 hevc", "30 h264", "90 hevc", "90 h264"], kit.Asked);
        // The channel isn't one that can't be played.
        Assert.Empty(kit.Kit.Unsupported);

        // The viewer's own try, and the HEVC is there again.
        kit.Answers = hevc => hevc ? HevcKit.Gives(true) : throw Problems.Limit("conversion_off");
        kit.Controller.Retry();
        kit.Clock.Flush();
        Assert.True(kit.Kit.Playing.Session.IsHevc);

        kit.Answers = hevc => throw (hevc ? Resting(1) : Problems.Limit("conversion_off"));
        kit.Controller.SessionEnded(kit.Kit.Playing.Session.Id, "ingest_ended");
        kit.Asked.Clear();
        kit.Clock.Advance(30 * 60_000);
        // Two questions a round, further apart each time, and then the viewer's.
        Assert.InRange(kit.Asked.Count, 2, 34);
        Assert.True(kit.Kit.Refused.Refusal is { Kind: LiveRefusalKind.Unavailable, RetryAtMs: null });
    }

    [Theory]
    [InlineData("conversion_limit")]
    [InlineData("conversion_too_slow")]
    public void WaitsForTheHevcAsWellWhenThereIsNoPlaceToConvert(string limit)
    {
        var kit = new HevcKit(hevc => throw (hevc ? Resting(30) : Problems.Limit(limit)));
        Assert.True(kit.Kit.Refused.Refusal is { Kind: LiveRefusalKind.Unavailable, Again: true });
        kit.Clock.Advance(30_000);
        Assert.Equal(["0 hevc", "0 h264", "30 hevc", "30 h264"], kit.Asked);
    }

    [Theory]
    [InlineData(60, 20, "20 h264")]
    [InlineData(20, 60, "20 hevc")]
    public void AsksAgainAfterTheShorterOfTwoRests(double hevc, double h264, string next)
    {
        var kit = new HevcKit(isHevc => throw Resting(isHevc ? hevc : h264));
        kit.Clock.Advance(19_000);
        Assert.Equal(["0 hevc", "0 h264"], kit.Asked);
        kit.Clock.Advance(1_000);
        Assert.Equal(next, kit.Asked[2]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void IsNotAskedForWithoutAPauseWhenTheServerStopsTakingIt(bool cannotConvert)
    {
        var kit = new HevcKit(hevc => throw (hevc || !cannotConvert ? Resting(30) : Problems.Limit("conversion_off")));
        kit.Clock.Advance(5_000);
        kit.Takes = false;
        kit.Clock.Advance(11 * 60_000);
        var times = kit.Asked.Select(asked => double.Parse(asked.Split(' ')[0])).ToArray();
        // After the first two, asked at once, each waits as long as the server says.
        for (var i = 2; i < times.Length; i++) Assert.True(times[i] - times[i - 1] > 28, string.Join(", ", kit.Asked));
        Assert.Null(kit.Kit.Refused.Refusal.RetryAtMs);
    }

    [Theory]
    [InlineData(true, 0)]
    [InlineData(false, 45)]
    public void GoesOnAsH264WhenItsStartComesToNothing(bool error, int seconds)
    {
        var kit = new HevcKit(hevc => !hevc ? HevcKit.Gives(false) : error ? throw Problems.Of(500, "internal_error") : LiveKit.Session("s", "starting"));
        kit.Kit.OnRead = id => Task.FromResult(LiveKit.Session(id, "starting"));
        kit.Clock.Advance(seconds * 1_000 + 2_000);
        Assert.Equal(2, kit.Asked.Count);
        Assert.EndsWith(" h264", kit.Asked[1]);
        Assert.False(kit.Kit.Playing.Session.IsHevc);
    }

    [Fact]
    public void CanBeHadOnTheViewersNextTryWhenOnlyTheSettingsWereLateAndTheServerWontConvert()
    {
        var kit = new HevcKit(hevc => hevc ? HevcKit.Gives(true) : throw Problems.Limit("conversion_off"), () => new TaskCompletionSource<int?>().Task);
        kit.Clock.Advance(2_000);
        Assert.True(kit.Kit.Refused.Refusal.Again);
        kit.Limit = () => Task.FromResult<int?>(null);
        kit.Controller.Retry();
        kit.Clock.Flush();
        Assert.Equal(["2 h264", "2 hevc"], kit.Asked);
        Assert.True(kit.Kit.Playing.Session.IsHevc);
    }

    [Fact]
    public void ADenialOrALimitOfTheViewersIsNoReasonToAskForH264()
    {
        var kit = new HevcKit(_ => throw Problems.Of(403, "permission_denied"));
        kit.Clock.Advance(60_000);
        Assert.Equal(LiveRefusalKind.Denied, kit.Kit.Refused.Refusal.Kind);
        kit.Answers = HevcKit.Gives;
        kit.Controller.Retry();
        kit.Clock.Flush();
        Assert.Equal(["0 hevc", "60 hevc"], kit.Asked);

        kit = new HevcKit(_ => throw Problems.Limit("viewer_streams"));
        kit.Clock.Advance(5_000);
        Assert.Equal(["0 hevc"], kit.Asked);
        Assert.Equal(LiveRefusalKind.StreamLimit, kit.Kit.Refused.Refusal.Kind);
    }

    [Fact]
    public void StaysPausedWhenItFailsUnderAPausedPictureAndStartsWithoutHevcOnPlay()
    {
        var kit = new HevcKit();
        kit.Controller.SetPaused(true);
        kit.Controller.PlayerFailed(noPicture: true);
        kit.Kit.Beats.Clear();
        kit.Clock.Advance(60_000);
        Assert.True(kit.Kit.Playing.Resting);
        Assert.Single(kit.Asked);
        // The session that failed is not kept alive for a stream nobody can see.
        Assert.Empty(kit.Kit.Beats);
        kit.Controller.Retry();
        kit.Clock.Flush();
        Assert.EndsWith(" h264", kit.Asked[1]);
        Assert.Equal("session-2", kit.Kit.Playing.Session.Id);
    }
}

/// <summary>The player of channels when a channel's own HEVC gives no picture here.</summary>
public sealed class LiveHevcPlaybackTests
{
    internal static ChannelKit Kit(bool rewind = false)
    {
        var kit = new ChannelKit { Capabilities = new LiveHevcCapabilities(() => Task.FromResult(true), () => Task.FromResult<int?>(null)), Rewind = rewind ? 600 : 0 };
        // The server gives what the start asked for.
        kit.OnStart = (channel, body) => Task.FromResult(Session(kit, $"s{kit.Starts.Count}", channel, body.ClientCapabilities.Count > 0));
        kit.OnRead = kit.OnBeat = id => Task.FromResult(Session(kit, id, kit.Player.ChannelId!, kit.Starts[int.Parse(id[1..]) - 1].Body.ClientCapabilities.Count > 0));
        return kit;
    }

    private static TvPlaySession Session(ChannelKit kit, string id, string channel, bool hevc)
        => kit.Session(id, channel) with { Playback = JsonDocument.Parse($$$"""{"video":{"codec":"{{{(hevc ? "hevc" : "h264")}}}"}}""").RootElement };

    private static bool[] Hevc(ChannelKit kit) => [.. kit.Starts.Select(start => start.Body.ClientCapabilities.ContainsKey("video_codecs"))];

    /// <summary>The picture stands still while so many segments a second come to mpv.</summary>
    private static void Stand(ChannelKit kit, double seconds, double segments = 0.5)
    {
        var relay = kit.Last;
        var sent = (double)relay.PicturesSent;
        for (var passed = 0d; passed < seconds; passed += 0.5)
        {
            relay.PicturesSent = (long)(sent += segments / 2);
            kit.Clock.Advance(500);
        }
    }

    [Fact]
    public void AChannelThatNeverShowsAPictureIsStartedAsH264UnderTheSameCover()
    {
        var kit = Kit();
        kit.Player.Start("a");
        kit.Clock.Flush();
        kit.Player.OnFileLoaded();
        Stand(kit, 8);
        Assert.Single(kit.Starts);
        Assert.Equal("Loading the picture", kit.Status);
        Stand(kit, 4);
        Assert.Equal([true, false], Hevc(kit));
        Assert.Equal("s1", kit.Starts[1].Body.ReplaceSessionId);
        Assert.True(kit.Covered);
        Assert.Equal("", kit.CoverTitle);
        kit.Show();
        Assert.False(kit.Covered);
        Assert.Empty(kit.Screen.Toasts);
        // For as long as the app runs.
        kit.Player.Pick("b");
        kit.Show();
        kit.Player.Pick("a");
        kit.Show();
        Assert.Equal([true, false, true, false], Hevc(kit));
    }

    [Fact]
    public void APictureThatStopsWhileItsStreamGoesOnIsTakenForOneThatCannotBeShown()
    {
        var kit = Kit().On("a");
        kit.Play(5);
        Stand(kit, 12);
        Assert.Equal([true, false], Hevc(kit));
    }

    [Fact]
    public void AnOutageOrOneLateSegmentIsNot()
    {
        var kit = Kit().On("a");
        kit.Play(5);
        // Nothing comes, and then one segment that ends what was there.
        Stand(kit, 20, segments: 0);
        kit.Last.PicturesSent++;
        Stand(kit, 12, segments: 0);
        // The picture stands two or three seconds longer than its stream.
        Stand(kit, 3);
        kit.Play(5);
        Stand(kit, 7);
        kit.Play(5);
        Assert.Single(kit.Starts);
        Assert.False(kit.Covered);
    }

    [Fact]
    public void TwoEarlyDeliveriesFollowedBySilenceAreAnOutage()
    {
        var kit = Kit().On("a");
        Stand(kit, 2, segments: 1);
        Stand(kit, 10, segments: 0);
        Stand(kit, 2, segments: 1);
        Assert.Single(kit.Starts);
    }

    [Theory]
    [InlineData(8)]
    [InlineData(10)]
    public void LongSegmentsWithoutAPictureStillLeadToFallback(int seconds)
    {
        var kit = Kit();
        kit.Player.Start("a");
        kit.Clock.Flush();
        kit.Last.Window = new(10, 110, seconds, null, true);
        for (var i = 0; i < 2; i++)
        {
            kit.Clock.Advance(seconds * 1_000 - 500);
            kit.Last.PicturesSent++;
            kit.Clock.Advance(500);
        }
        Assert.Equal([true, false], Hevc(kit));
    }

    [Theory]
    [InlineData(2, 12, 0)]
    [InlineData(6, null, 0)]
    [InlineData(6, null, 500)]
    public void SixSecondBurstsWithoutAPictureLeadToFallbackOnlyOnAFreshDelivery(int target, int? holdBack, int splitMs)
    {
        var kit = Kit();
        kit.Player.Start("a");
        kit.Clock.Flush();
        kit.Last.Window = new(10, 110, target, holdBack, true);
        kit.Last.SegmentDuration = 2;
        kit.Last.PicturesSent += 3;
        kit.Clock.Advance(6_000);
        kit.Last.PicturesSent++;
        if (splitMs > 0) kit.Clock.Advance(splitMs);
        kit.Last.PicturesSent += 2;
        kit.Clock.Advance(6_000 - splitMs);
        Assert.Single(kit.Starts);
        kit.Last.PicturesSent += 3;
        kit.Clock.Advance(500);
        Assert.Equal([true, false], Hevc(kit));
    }

    [Theory]
    [InlineData(8_500)]
    [InlineData(9_000)]
    public void TwoIsolatedSegmentsAreNotABurstEvenWithLongHoldBack(int gapMs)
    {
        var kit = Kit();
        kit.Player.Start("a");
        kit.Clock.Flush();
        kit.Last.Window = new(10, 110, 2, 12, true);
        kit.Last.PicturesSent++;
        kit.Clock.Advance(gapMs);
        kit.Last.PicturesSent++;
        kit.Clock.Advance(500);
        kit.Screen.Position = 98; // Twelve seconds behind the media edge.
        kit.Show();
        kit.Play(5);
        Assert.Equal([true], Hevc(kit));
        Assert.Single(kit.Relays);
        Assert.False(kit.Covered);
    }

    [Fact]
    public void APausedPictureIsNotMissing()
    {
        var kit = Kit(rewind: true).On("a");
        kit.Play(5);
        kit.Player.SetPaused(true);
        Stand(kit, 40);
        Assert.Single(kit.Starts);
        Assert.False(kit.Covered);
    }

    [Theory]
    [InlineData(-16, 1, true)]  // MPV_ERROR_NOTHING_TO_PLAY
    [InlineData(-16, 0, false)]
    [InlineData(-13, 1, false)] // MPV_ERROR_LOADING_FAILED
    public void NothingToPlayExcludesHevcOnlyAfterPictureDelivery(int error, int pictures, bool fallback)
    {
        var kit = Kit();
        kit.Player.Start("a");
        kit.Clock.Flush();
        kit.Last.PicturesSent = pictures;
        kit.Player.OnInputFailed(kit.Last.Number, PlaybackRouteFailureClassifier.FromMpvError(error));
        kit.Clock.Advance(5_000);
        Assert.Equal(fallback ? new[] { true, false } : new[] { true }, Hevc(kit));
    }

    [Theory]
    [InlineData(PlaybackRouteFailure.Decoder, true)]
    [InlineData(PlaybackRouteFailure.MediaLoad, false)]
    public void OnlyADecoderErrorBeforeTheFirstPictureExcludesHevc(PlaybackRouteFailure failure, bool fallback)
    {
        var kit = Kit();
        kit.Player.Start("a");
        kit.Clock.Flush();
        kit.Player.OnInputFailed(kit.Last.Number, failure);
        kit.Clock.Advance(5_000);
        Assert.Equal(fallback ? new[] { true, false } : new[] { true }, Hevc(kit));
    }

    [Fact]
    public void ADecoderThatMpvGivesUpOnIsSeenAtOnceAndOnlyForHevc()
    {
        var kit = Kit().On("a");
        kit.Screen.HasVideo = false;
        kit.Clock.Advance(500);
        kit.Clock.Flush();
        Assert.Equal([true, false], Hevc(kit));
        // H.264 is the last there is: it is not started over and over.
        kit.Show();
        kit.Play(10);
        Assert.Equal(2, kit.Starts.Count);
    }

    [Fact]
    public void AViewerWhoHadGoneBackIsThereAgainInTheOtherStreamBeforeItShows()
    {
        var kit = Kit(rewind: true).On("a");
        kit.Last.Window = new(10, 310, 4, null, true);
        kit.Screen.Position = 298;
        kit.Clock.Advance(500);
        kit.Player.SeekBehind(100);
        kit.Player.OnPictureShown();
        kit.Clock.Flush();
        var behind = kit.Bar.GetProperty("behind").GetDouble();
        Assert.InRange(behind, 98, 102);
        kit.Screen.HasVideo = false;
        kit.Clock.Advance(500);
        kit.Clock.Flush();
        kit.Screen.HasVideo = true;
        Assert.Equal([true, false], Hevc(kit));
        // Another timeline, with as much of the channel.
        kit.Last.Window = new(10, 310, 4, null, true);
        kit.Screen.Position = 298;
        kit.Screen.Told.Clear();
        kit.Player.OnFileLoaded();
        kit.Player.OnPictureShown();
        kit.Clock.Flush();
        // The live picture is never seen: the cover goes with the one the viewer had.
        Assert.True(kit.Covered);
        Assert.StartsWith("seek ", kit.Screen.Told[^1]);
        kit.Player.OnPictureShown();
        kit.Clock.Flush();
        Assert.False(kit.Covered);
        Assert.False(kit.AtLive);
        Assert.InRange(kit.Bar.GetProperty("behind").GetDouble(), behind - 2, behind + 3);
        Assert.Empty(kit.Screen.Toasts);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void RestorationUsesTheMediaEdgeAndDoesNotHideAPlayingReplacement(bool missed, bool restarted)
    {
        var kit = Kit(rewind: true).On("a");
        kit.Last.Window = new(10, 310, 4, 12, true);
        kit.Screen.Position = 298;
        kit.Player.SeekBehind(100);
        kit.Player.OnPictureShown();
        kit.Clock.Flush();
        Assert.Equal(198, kit.Screen.Position);
        kit.Screen.HasVideo = false;
        kit.Clock.Advance(500);
        kit.Screen.HasVideo = true;
        kit.Last.Window = new(10, 310, 2, 6, true);
        kit.Screen.Position = 304;
        kit.Screen.Lags = missed;
        kit.Show();
        Assert.True(kit.Covered);
        Assert.Equal("seek 198", kit.Screen.Told[^1]);
        if (restarted) kit.Screen.Position = 302;
        if (!missed || restarted) kit.Player.OnPictureShown();
        kit.Clock.Flush();
        if (missed) kit.Play(4);
        Assert.False(kit.Covered);
        Assert.Equal(missed, kit.AtLive);
        Assert.Equal(missed ? 1 : 0, kit.Screen.Toasts.Count);
        Assert.Equal(2, kit.Relays.Count);
    }

    [Fact]
    public void APlaceInOneChannelIsNoneInTheNext()
    {
        var kit = Kit(rewind: true).On("a");
        kit.Capabilities.HevcFailed("b");
        kit.Last.Window = new(10, 310, 4, null, true);
        kit.Screen.Position = 298;
        kit.Clock.Advance(500);
        kit.Player.SeekBehind(100);
        kit.Player.OnPictureShown();
        kit.Clock.Flush();
        kit.Player.Step(ChannelStep.Up);
        kit.Clock.Flush();
        kit.Last.Window = new(10, 310, 4, null, true);
        kit.Screen.Position = 298;
        kit.Show();
        Assert.Equal([true, false], Hevc(kit));
        Assert.False(kit.Covered);
        Assert.True(kit.AtLive);
        Assert.Equal(298, kit.Screen.Position);
    }

    [Fact]
    public void APlaceTheOtherStreamDoesNotHoldIsLiveAgainAndSaid()
    {
        var kit = Kit(rewind: true).On("a");
        kit.Last.Window = new(10, 310, 4, null, true);
        kit.Screen.Position = 298;
        kit.Clock.Advance(500);
        kit.Player.SeekBehind(100);
        kit.Player.OnPictureShown();
        kit.Clock.Flush();
        kit.Screen.HasVideo = false;
        kit.Clock.Advance(500);
        kit.Clock.Flush();
        kit.Screen.HasVideo = true;
        kit.Show();
        Assert.False(kit.Covered);
        Assert.True(kit.AtLive);
        Assert.Equal("The channel's stream restarted, so it picks up at live.", Assert.Single(kit.Screen.Toasts).Text);
    }
}
