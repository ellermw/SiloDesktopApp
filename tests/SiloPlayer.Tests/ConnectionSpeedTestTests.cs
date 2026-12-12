using System.Net;
using System.Net.Http.Headers;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Playback;
using SiloPlayer.Core.Services;

namespace SiloPlayer.Tests;

public sealed class ConnectionSpeedTestTests
{
    private static PlaybackCapabilityV3 Capability => new()
    {
        Features = ["connection_speed_v1", "buffering_quality_v1"],
        BandwidthProbeUrl = "/api/v2/playback/bandwidth-probe?media_path=true",
    };

    [Fact]
    public async Task MediaProxyRedirectFollowsSignedUrlWithoutSessionHeaders()
    {
        using var wire = new ProbeWire();
        using var http = new HttpClient(wire) { DefaultRequestVersion = HttpVersion.Version20 };
        var client = Client(http);
        await client.MeasurePlaybackConnectionAsync(client.CaptureIdentityContext(), Capability, true, "ethernet", default);
        Assert.Equal(2, wire.Requests.Count);
        Assert.True(wire.Requests[0].Authorized);
        Assert.False(wire.Requests[0].ProfileGrant);
        Assert.Contains("media_path=true&size=1000000000", wire.Requests[0].Path);
        Assert.Equal("media.fixture.invalid", wire.Requests[1].Host);
        Assert.False(wire.Requests[1].Authorized);
        Assert.False(wire.Requests[1].AnyIdentity);
        Assert.All(wire.Requests, r => { Assert.Equal(HttpVersion.Version20, r.Version); Assert.True(r.NoStore); Assert.True(r.Binary); });
    }

    [Theory]
    [InlineData("http://media.fixture.invalid/stream/bandwidth-probe/fixture", false)]
    [InlineData("https://user:password@media.fixture.invalid/stream/bandwidth-probe/fixture", false)]
    [InlineData("file:///probe", false)]
    [InlineData("https://media.fixture.invalid/loop", true)]
    public async Task RedirectsRejectDowngradesCredentialsAndUnboundedChains(string location, bool loop)
    {
        using var wire = new ProbeWire { Redirect = location, Loop = loop };
        using var http = new HttpClient(wire);
        var client = Client(http);
        await Assert.ThrowsAsync<InvalidDataException>(() => client.MeasurePlaybackConnectionAsync(client.CaptureIdentityContext(), Capability, true, "wifi", default));
        Assert.InRange(wire.Requests.Count, 1, 6);
    }

    [Fact]
    public async Task RateLimitOnMediaProxyRetainsRetryAfter()
    {
        using var wire = new ProbeWire { MediaStatus = HttpStatusCode.TooManyRequests };
        using var http = new HttpClient(wire);
        var client = Client(http);
        var error = await Assert.ThrowsAsync<ApiException>(() => client.MeasurePlaybackConnectionAsync(client.CaptureIdentityContext(), Capability, true, "wifi", default));
        Assert.Equal(429, error.StatusCode);
        Assert.Equal(7, error.RetryAfterSeconds);
        Assert.Equal("Try again in 7 seconds", error.Message);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SavedResultSurvivesReadFailureButRejectedSaveIsDistinct(bool rejectSave)
    {
        using var wire = new ServiceWire { RejectSave = rejectSave };
        using var http = new HttpClient(wire); var client = Client(http);
        var service = PlaybackConnectionService.For(new PlaybackApi(client));
        if (rejectSave) await Assert.ThrowsAsync<ConnectionProbeNotSavedException>(() => service.TestAsync("fixture", false, "ethernet"));
        else Assert.True((await service.TestAsync("fixture", false, "ethernet")).Kbps >= 100);
        Assert.Equal(1, wire.Reports);
        Assert.Null(service.State);
    }

    [Fact]
    public async Task RefreshOnSameLinkDoesNotCancelManualTestAndPlaybackDoes()
    {
        using var wire = new ServiceWire(); using var http = new HttpClient(wire); var client = Client(http);
        var service = PlaybackConnectionService.For(new PlaybackApi(client));
        var test = service.TestAsync("fixture", false, "ethernet");
        await wire.Started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await service.RefreshAsync("fixture", false, "ethernet", true);
        Assert.True((await test).Kbps >= 100);
        var blocked = service.TestAsync("fixture", false, "ethernet");
        service.SetMediaActive(true);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => blocked);
        Assert.Equal(1, wire.Reports);
    }

    [Fact]
    public async Task FutureRetestRechecksTheConnectionAndProbesOnceWhenDue()
    {
        var clock = new RetestClock();
        using var wire = new RetestWire(clock) { RetestAfter = clock.GetUtcNow().AddMinutes(10) };
        using var http = new HttpClient(wire);
        var service = new PlaybackConnectionService(new PlaybackApi(Client(http)), clock);

        await service.RefreshAsync("fixture", false, "ethernet", true);
        Assert.Equal(wire.RetestAfter, service.State!.RetestAfter);
        clock.Advance(TimeSpan.FromMinutes(9));
        Assert.Equal(1, wire.Reads);
        Assert.Equal(0, wire.Probes);
        var settling = clock.WatchTimer();
        clock.Advance(TimeSpan.FromMinutes(1));
        await settling.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(2, wire.Reads);
        Assert.Equal(0, wire.Probes);
        clock.Advance(TimeSpan.FromSeconds(5));
        await wire.ProbeStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(3, wire.Reads);
        Assert.Equal(1, wire.Probes);
    }

    [Fact]
    public async Task FailedBackgroundReadRestoresRetestThatBecameDueWhileBlocked()
    {
        var clock = new RetestClock();
        using var wire = new RetestWire(clock) { RetestAfter = clock.GetUtcNow().AddMinutes(10), BlockReadNumber = 2 };
        using var http = new HttpClient(wire);
        var service = new PlaybackConnectionService(new PlaybackApi(Client(http)), clock);
        await service.RefreshAsync("fixture", false, "ethernet", true);

        clock.Advance(TimeSpan.FromSeconds(599));
        var refresh = service.RefreshAsync("fixture", false, "ethernet", true);
        await wire.ReadStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        clock.Advance(TimeSpan.FromSeconds(2));
        wire.FailReads = true;
        wire.ReleaseRead.SetResult();
        await Assert.ThrowsAsync<ApiException>(() => refresh);
        Assert.True(clock.HasTimer);
        Assert.Equal(0, wire.Probes);

        wire.FailReads = false;
        var settling = clock.WatchTimer();
        clock.Advance(TimeSpan.FromMilliseconds(1));
        await settling.WaitAsync(TimeSpan.FromSeconds(5));
        clock.Advance(TimeSpan.FromSeconds(5));
        await wire.ProbeStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, wire.Probes);
    }

    [Fact]
    public async Task RefusedElapsedRetestWaitsForAnotherCheckAfterRetryAfter()
    {
        var clock = new RetestClock();
        using var wire = new RetestWire(clock) { RetestAfter = clock.GetUtcNow().AddSeconds(-1) };
        using var http = new HttpClient(wire);
        var service = new PlaybackConnectionService(new PlaybackApi(Client(http)), clock);

        var refresh = service.RefreshAsync("fixture", false, "ethernet", true);
        clock.Advance(TimeSpan.FromSeconds(4));
        Assert.Equal(0, wire.Probes);
        clock.Advance(TimeSpan.FromSeconds(1));
        await Assert.ThrowsAsync<ApiException>(() => refresh);
        Assert.False(clock.HasTimer);
        clock.Advance(TimeSpan.FromSeconds(6));
        await service.RefreshAsync("fixture", false, "ethernet", true);
        Assert.Equal(1, wire.Probes);
        Assert.False(clock.HasTimer);
        clock.Advance(TimeSpan.FromSeconds(2));
        var retry = service.RefreshAsync("fixture", false, "ethernet", true);
        clock.Advance(TimeSpan.FromSeconds(5));
        await Assert.ThrowsAsync<ApiException>(() => retry);
        Assert.Equal(2, wire.Probes);
        Assert.False(clock.HasTimer);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OnlyASavedRecoveryProbeConsumesTheDeadline(bool reject)
    {
        var clock = new RetestClock();
        using var wire = new RetestWire(clock)
        {
            RetestAfter = clock.GetUtcNow(),
            ReportStatus = reject ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.NoContent,
        };
        using var http = new HttpClient(wire);
        var service = new PlaybackConnectionService(new PlaybackApi(Client(http)), clock);
        var first = service.RefreshAsync("fixture", false, "ethernet", true);
        clock.Advance(TimeSpan.FromSeconds(5));
        if (reject) await Assert.ThrowsAsync<ConnectionProbeNotSavedException>(() => first);
        else await first;
        Assert.Equal(1, wire.Probes);
        Assert.False(clock.HasTimer);

        var next = service.RefreshAsync("fixture", false, "ethernet", true);
        clock.Advance(TimeSpan.FromSeconds(5));
        if (reject) await Assert.ThrowsAsync<ApiException>(() => next);
        else await next;
        Assert.Equal(reject ? 2 : 1, wire.Probes);
        Assert.False(clock.HasTimer);
    }

    [Theory]
    [InlineData("playback")]
    [InlineData("sign-out")]
    [InlineData("server-change")]
    public async Task AStoppedScheduleCannotWakeAndRead(string stop)
    {
        var clock = new RetestClock();
        using var wire = new RetestWire(clock) { RetestAfter = clock.GetUtcNow().AddMinutes(10) };
        using var http = new HttpClient(wire);
        var client = Client(http);
        var service = new PlaybackConnectionService(new PlaybackApi(client), clock);
        await service.RefreshAsync("fixture", false, "ethernet", true);
        Assert.True(clock.HasTimer);

        switch (stop)
        {
            case "playback": service.SetMediaActive(true); break;
            case "sign-out": service.Retire(); break;
            case "server-change": client.SetBaseUrl("https://other.fixture.invalid"); break;
        }
        Assert.False(clock.HasTimer);
        clock.Advance(TimeSpan.FromMinutes(10));
        Assert.Equal(1, wire.Reads);
        Assert.Equal(0, wire.Probes);
        if (stop == "playback")
        {
            service.SetMediaActive(false);
            Assert.True(clock.HasTimer);
            var settling = clock.WatchTimer();
            clock.Advance(TimeSpan.FromMilliseconds(1));
            await settling.WaitAsync(TimeSpan.FromSeconds(5));
            clock.Advance(TimeSpan.FromSeconds(5));
            await wire.ProbeStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public async Task ThemeMusicCancelsAProbeAndOnlyTheLastPlayerReleasesTheLink()
    {
        var clock = new RetestClock();
        using var wire = new RetestWire(clock) { RetestAfter = clock.GetUtcNow(), BlockFirstProbe = true };
        using var http = new HttpClient(wire);
        var service = new PlaybackConnectionService(new PlaybackApi(Client(http)), clock);
        var refresh = service.PlaybackEndedAsync("fixture", false, "ethernet", true);
        clock.Advance(TimeSpan.FromSeconds(5));
        await wire.ProbeStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var loading = service.AcquireMediaActivity();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => refresh);
        var theme = service.AcquireMediaActivity();
        loading.Dispose();
        service.SetMediaActive(true);
        service.SetMediaActive(false);
        Assert.True(service.IsMediaActive);
        Assert.False(clock.HasTimer);
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.TestAsync("fixture", false, "ethernet"));
        service.SetMediaActive(true);
        theme.Dispose();
        Assert.True(service.IsMediaActive);
        Assert.False(clock.HasTimer);
        service.SetMediaActive(false);
        Assert.True(clock.HasTimer);
        using (service.AcquireMediaActivity())
        {
            clock.Advance(TimeSpan.FromMinutes(1));
            Assert.False(clock.HasTimer);
            Assert.Equal(1, wire.Probes);
        }
        Assert.False(service.IsMediaActive);
        Assert.True(clock.HasTimer);
        service.Retire();
    }

    [Fact]
    public async Task SettingsReadRearmsTheExistingScheduleAtTheNewDeadline()
    {
        var clock = new RetestClock();
        using var wire = new RetestWire(clock) { RetestAfter = clock.GetUtcNow().AddMinutes(5) };
        using var http = new HttpClient(wire);
        var service = new PlaybackConnectionService(new PlaybackApi(Client(http)), clock);
        await service.RefreshAsync("fixture", false, "ethernet", true);
        wire.RetestAfter = clock.GetUtcNow().AddMinutes(10);
        await service.RefreshAsync("fixture", false, "ethernet", false);

        clock.Advance(TimeSpan.FromMinutes(5));
        Assert.Equal(2, wire.Reads);
        Assert.Equal(0, wire.Probes);
        var settling = clock.WatchTimer();
        clock.Advance(TimeSpan.FromMinutes(5));
        await settling.WaitAsync(TimeSpan.FromSeconds(5));
        clock.Advance(TimeSpan.FromSeconds(5));
        await wire.ProbeStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(4, wire.Reads);
        Assert.Equal(1, wire.Probes);
    }

    [Fact]
    public async Task RateLimitPreventsAnOtherwiseDueRetest()
    {
        var clock = new RetestClock();
        using var wire = new RetestWire(clock) { RetestAfter = clock.GetUtcNow().AddSeconds(5) };
        using var http = new HttpClient(wire);
        var service = new PlaybackConnectionService(new PlaybackApi(Client(http)), clock);
        await Assert.ThrowsAsync<ApiException>(() => service.TestAsync("fixture", false, "ethernet"));

        await service.RefreshAsync("fixture", false, "ethernet", true);
        clock.Advance(TimeSpan.FromSeconds(5));
        await service.RefreshAsync("fixture", false, "ethernet", true);
        Assert.Equal(1, wire.Probes);
        clock.Advance(TimeSpan.FromSeconds(2));
        var refresh = service.RefreshAsync("fixture", false, "ethernet", true);
        clock.Advance(TimeSpan.FromSeconds(5));
        await Assert.ThrowsAsync<ApiException>(() => refresh);
        Assert.Equal(2, wire.Probes);
    }

    [Theory]
    [InlineData(true, false, 2)]
    [InlineData(false, true, 2)]
    [InlineData(false, false, 1)]
    public async Task PlaybackEndReadsOnceWhenThePlanOrConnectionWasLimited(bool planLimit, bool learnedLimit, int reads)
    {
        var clock = new RetestClock();
        using var wire = new RetestWire(clock) { HasLimit = learnedLimit };
        using var http = new HttpClient(wire);
        var service = new PlaybackConnectionService(new PlaybackApi(Client(http)), clock);
        await service.RefreshAsync("fixture", false, "ethernet", true);

        service.SetMediaActive(true);
        service.SetMediaActive(false);
        await service.PlaybackEndedAsync("fixture", false, "ethernet", planLimit);
        await service.PlaybackEndedAsync("fixture", false, "ethernet", false);
        Assert.Equal(reads, wire.Reads);
        Assert.Equal(0, wire.Probes);
    }

    [Theory]
    [InlineData(true, 3)]
    [InlineData(false, 2)]
    public async Task SettingsReadDuringPauseKeepsEndReadUnlessLimitWasCleared(bool stillLimited, int expectedReads)
    {
        var clock = new RetestClock();
        using var wire = new RetestWire(clock);
        using var http = new HttpClient(wire);
        var service = new PlaybackConnectionService(new PlaybackApi(Client(http)), clock);
        await service.RefreshAsync("fixture", false, "ethernet", true);
        service.SetMediaActive(true);
        service.SetMediaActive(false);
        wire.HasLimit = stillLimited;
        await service.RefreshAsync("fixture", false, "ethernet", false);
        Assert.Equal(2, wire.Reads);

        await service.PlaybackEndedAsync("fixture", false, "ethernet", planLimited: false);
        Assert.Equal(expectedReads, wire.Reads);
        await service.PlaybackEndedAsync("fixture", false, "ethernet", planLimited: false);
        Assert.Equal(expectedReads, wire.Reads);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnlimitedSuccessorRetriesInterruptedLimitedReadOnlyForSameOwner(bool changeOwner)
    {
        var clock = new RetestClock();
        using var wire = new RetestWire(clock) { BlockReadNumber = 1, RetestAfter = clock.GetUtcNow().AddMinutes(10) };
        using var http = new HttpClient(wire);
        var client = Client(http);
        var service = new PlaybackConnectionService(new PlaybackApi(client), clock);
        service.SetMediaActive(true);
        var ending = service.PlaybackEndedAsync("fixture", false, "ethernet", true);
        await wire.ReadStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        service.SetMediaActive(true);
        wire.ReleaseRead.SetResult();
        try { await ending; } catch (OperationCanceledException) { }
        Assert.Null(service.State);
        if (changeOwner) client.SetProfile("replacement");
        service.SetMediaActive(false);
        await service.PlaybackEndedAsync("fixture", false, "ethernet", false);
        await service.PlaybackEndedAsync("fixture", false, "ethernet", false);
        Assert.Equal(changeOwner ? 1 : 2, wire.Reads);
        Assert.Equal(!changeOwner, clock.HasTimer);
        if (!changeOwner) Assert.Equal(wire.RetestAfter, service.State!.RetestAfter);
        service.Retire();
    }

    [Fact]
    public async Task ResetSupersedesDelayedLimitedPlaybackRead()
    {
        var clock = new RetestClock();
        using var wire = new RetestWire(clock) { BlockReadNumber = 1, AllowReset = true, RetestAfter = clock.GetUtcNow().AddMinutes(10) };
        using var http = new HttpClient(wire);
        var service = new PlaybackConnectionService(new PlaybackApi(Client(http)), clock);
        var old = service.PlaybackEndedAsync("fixture", false, "ethernet", true);
        await wire.ReadStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await service.ResetAsync();
        Assert.Equal(2, wire.Reads);
        Assert.Null(service.State!.LearnedLimit);
        wire.ReleaseRead.SetResult();
        try { await old; } catch (OperationCanceledException) { }
        Assert.Null(service.State!.LearnedLimit);
        Assert.Null(service.State.RetestAfter);
        Assert.False(clock.HasTimer);
    }

    [Fact]
    public async Task CancelledMeasurementCanTryTheSameRetestAfterPlayback()
    {
        var clock = new RetestClock();
        using var wire = new RetestWire(clock) { RetestAfter = clock.GetUtcNow(), BlockFirstProbe = true };
        using var http = new HttpClient(wire);
        var service = new PlaybackConnectionService(new PlaybackApi(Client(http)), clock);
        var refresh = service.RefreshAsync("fixture", false, "ethernet", true);
        clock.Advance(TimeSpan.FromSeconds(5));
        await wire.ProbeStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        service.SetMediaActive(true);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => refresh);

        service.SetMediaActive(false);
        var afterPlayback = service.PlaybackEndedAsync("fixture", false, "ethernet", false);
        clock.Advance(TimeSpan.FromSeconds(5));
        await Assert.ThrowsAsync<ApiException>(() => afterPlayback);
        Assert.Equal(2, wire.Probes);
    }

    [Theory]
    [InlineData("read")]
    [InlineData("manual")]
    [InlineData("reset")]
    public async Task FailedOperationRestoresTheLastKnownRetest(string operation)
    {
        var clock = new RetestClock();
        using var wire = new RetestWire(clock) { RetestAfter = clock.GetUtcNow().AddMinutes(10) };
        using var http = new HttpClient(wire);
        var service = new PlaybackConnectionService(new PlaybackApi(Client(http)), clock);
        await service.RefreshAsync("fixture", false, "ethernet", true);
        if (operation == "read") wire.FailReads = true;

        await Assert.ThrowsAsync<ApiException>(() => operation switch
        {
            "read" => service.RefreshAsync("fixture", false, "ethernet", false),
            "manual" => service.TestAsync("fixture", false, "ethernet"),
            _ => service.ResetAsync(),
        });
        Assert.True(clock.HasTimer);
        Assert.Equal(wire.RetestAfter, service.State!.RetestAfter);
        service.Retire();
    }

    [Fact]
    public async Task OlderConnectionWithAProvenReadingDoesNotScheduleAProbe()
    {
        var clock = new RetestClock();
        using var wire = new RetestWire(clock) { SupportsRecovery = false };
        using var http = new HttpClient(wire);
        var service = new PlaybackConnectionService(new PlaybackApi(Client(http)), clock);

        await service.RefreshAsync("fixture", false, "ethernet", true);
        Assert.Null(service.State!.RetestAfter);
        Assert.False(clock.HasTimer);
        Assert.Equal(0, wire.Probes);
    }

    private sealed class RetestWire(RetestClock clock) : HttpMessageHandler
    {
        public DateTimeOffset? RetestAfter { get; set; }
        public bool HasLimit { get; set; } = true;
        public bool AllowReset { get; init; }
        public int BlockReadNumber { get; init; }
        public TaskCompletionSource ReadStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseRead { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool SupportsRecovery { get; init; } = true;
        public bool BlockFirstProbe { get; init; }
        public HttpStatusCode? ReportStatus { get; init; }
        public bool FailReads { get; set; }
        public TaskCompletionSource ProbeStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Reads;
        public int Probes;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/capabilities"))
                return new(HttpStatusCode.OK)
                {
                    Content = new StringContent(SupportsRecovery
                        ? """{"features":["connection_speed_v1","buffering_quality_v1","connection_recovery_v1"],"bandwidth_probe_url":"/probe"}"""
                        : """{"features":["connection_speed_v1","buffering_quality_v1"],"bandwidth_probe_url":"/probe"}""")
                };
            if (path.EndsWith("/learned-limit"))
            {
                if (!AllowReset) return new(HttpStatusCode.ServiceUnavailable);
                HasLimit = false;
                RetestAfter = null;
                return new(HttpStatusCode.NoContent);
            }
            if (path.EndsWith("/connection"))
            {
                var read = Interlocked.Increment(ref Reads);
                var now = clock.GetUtcNow();
                var state = new Dictionary<string, object?>
                {
                    ["probe"] = new { kbps = 16000, lower_bound = false, measured_at = now },
                };
                if (HasLimit) state["learned_limit"] = new { kbps = 5000, observed_at = now.AddMinutes(-1), expires_at = now.AddMinutes(19) };
                if (RetestAfter is { } at) state["retest_after"] = at;
                if (read == BlockReadNumber)
                {
                    ReadStarted.SetResult();
                    // Deliberately finish the old snapshot even if the caller canceled it.
                    await ReleaseRead.Task.WaitAsync(TimeSpan.FromSeconds(5));
                }
                if (FailReads) return new(HttpStatusCode.ServiceUnavailable);
                return new(HttpStatusCode.OK)
                {
                    Content = new StringContent(System.Text.Json.JsonSerializer.Serialize(state))
                };
            }
            if (path.EndsWith("/results") && ReportStatus is { } status) return new(status);
            Assert.Equal("/probe", path);
            var count = Interlocked.Increment(ref Probes);
            ProbeStarted.TrySetResult();
            if (ReportStatus != null && count == 1)
                return new(HttpStatusCode.OK) { Content = new StreamContent(new PacedStream()) };
            if (BlockFirstProbe && count == 1) await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return new(HttpStatusCode.TooManyRequests)
            {
                Headers = { RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(7)) }
            };
        }
    }

    private sealed class RetestClock : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 12, 12, 12, 0, 0, TimeSpan.Zero);
        private ScheduledTimer? _timer;
        private TaskCompletionSource? _nextTimer;

        public bool HasTimer => _timer is { Disposed: false };
        public Task WatchTimer()
        {
            _nextTimer = new(TaskCreationOptions.RunContinuationsAsynchronously);
            return _nextTimer.Task;
        }
        public override DateTimeOffset GetUtcNow() => _now;
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            Assert.False(HasTimer);
            Assert.Equal(Timeout.InfiniteTimeSpan, period);
            var timer = _timer = new ScheduledTimer(callback, state, _now + dueTime);
            Interlocked.Exchange(ref _nextTimer, null)?.TrySetResult();
            return timer;
        }
        public void Advance(TimeSpan amount)
        {
            _now += amount;
            if (_timer is { Disposed: false } timer && timer.DueAt <= _now) timer.Fire();
        }

        private sealed class ScheduledTimer(TimerCallback callback, object? state, DateTimeOffset dueAt) : ITimer
        {
            public DateTimeOffset DueAt { get; } = dueAt;
            public bool Disposed { get; private set; }
            public void Fire()
            {
                Disposed = true;
                callback(state);
            }
            public bool Change(TimeSpan dueTime, TimeSpan period) => throw new NotSupportedException();
            public void Dispose() => Disposed = true;
            public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
        }
    }

    private sealed class ServiceWire : HttpMessageHandler
    {
        internal bool RejectSave;
        internal int Reports;
        internal TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/capabilities")) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            { Content = new StringContent("""{"features":["connection_speed_v1","buffering_quality_v1"],"bandwidth_probe_url":"/probe"}""") });
            if (path.EndsWith("/results")) { Reports++; return Task.FromResult(new HttpResponseMessage(RejectSave ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.NoContent)); }
            if (path.EndsWith("/connection")) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
            Started.TrySetResult();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new PacedStream()) });
        }
    }
    private sealed class PacedStream : Stream
    {
        private int _read;
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            if (_read++ == 0) return Math.Min(64000, buffer.Length);
            await Task.Delay(550, ct);
            return _read == 2 ? Math.Min(64000, buffer.Length) : 0;
        }
        public override bool CanRead => true; public override bool CanSeek => false; public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException(); public override long Position { get => 0; set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush() => throw new NotSupportedException(); public override long Seek(long o, SeekOrigin s) => throw new NotSupportedException();
        public override void SetLength(long v) => throw new NotSupportedException(); public override void Write(byte[] b, int o, int c) => throw new NotSupportedException();
    }

    private static SiloApiClient Client(HttpClient http)
    {
        var client = new SiloApiClient(http);
        client.SetBaseUrl("https://api.fixture.invalid"); client.SetAccessToken("fixture-access"); client.SetProfile("fixture", "fixture-pin");
        client.SetDeviceMetadata("fixture-device", "fixture", "windows");
        return client;
    }

    [Fact]
    public async Task ProbeRefreshesExpiredAccountAccessBeforeFollowingMediaRedirect()
    {
        using var wire = new ProbeWire { UnauthorizedOnce = true }; using var http = new HttpClient(wire);
        var client = Client(http); var refreshed = 0;
        client.SetTokenRefresher(_ => { refreshed++; client.SetAccessToken("fixture-renewed"); return Task.FromResult(true); });
        await client.MeasurePlaybackConnectionAsync(client.CaptureIdentityContext(), Capability, true, "wifi", default);
        Assert.Equal(1, refreshed); Assert.Equal(3, wire.Requests.Count);
        Assert.All(wire.Requests, r => Assert.False(r.ProfileGrant));
        Assert.False(wire.Requests[^1].AnyIdentity);
    }

    [Fact]
    public async Task IdentityChangeStopsBeforeFollowingSignedMediaUrl()
    {
        using var wire = new ProbeWire(); using var http = new HttpClient(wire); var client = Client(http);
        wire.BeforeResponse = () => client.SetProfile("replacement");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.MeasurePlaybackConnectionAsync(client.CaptureIdentityContext(), Capability, true, "wifi", default));
        Assert.Single(wire.Requests);
    }

    private sealed class ProbeWire : HttpMessageHandler
    {
        public string Redirect = "https://media.fixture.invalid/stream/bandwidth-probe/fixture?size=1000000000";
        public bool Loop;
        public bool UnauthorizedOnce;
        public Action? BeforeResponse;
        public HttpStatusCode MediaStatus = HttpStatusCode.OK;
        public List<(string Host, string Path, bool Authorized, bool ProfileGrant, bool AnyIdentity, Version Version, bool NoStore, bool Binary)> Requests = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add((request.RequestUri!.Host, request.RequestUri.PathAndQuery,
                request.Headers.Contains("X-Profile-Id"), request.Headers.Contains("X-Profile-Token"),
                request.Headers.Authorization != null || request.Headers.Any(h => h.Key.StartsWith("X-Profile") || h.Key.StartsWith("X-Silo-Device")),
                request.Version, request.Headers.CacheControl?.NoStore == true, request.Headers.Accept.Any(h => h.MediaType == "application/octet-stream")));
            BeforeResponse?.Invoke();
            if (UnauthorizedOnce && Requests.Count == 1) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
            var redirect = Requests.Count == (UnauthorizedOnce ? 2 : 1) || Loop;
            var response = new HttpResponseMessage(redirect ? HttpStatusCode.TemporaryRedirect : MediaStatus) { Content = new ByteArrayContent([]) };
            if (redirect) response.Headers.Location = new Uri(Redirect);
            if (MediaStatus == HttpStatusCode.TooManyRequests) response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(7));
            return Task.FromResult(response);
        }
    }
}
