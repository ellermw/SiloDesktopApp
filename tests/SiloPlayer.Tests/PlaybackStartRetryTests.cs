using System.Net;
using System.Text;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Playback;
using SiloPlayer.Core.Services;

namespace SiloPlayer.Tests;

/// <summary>A playback start rides out a short server outage (official #5982 and #6711).</summary>
public sealed class PlaybackStartRetryTests
{
    private const string Capabilities = "/api/v2/playback/capabilities";
    private const string Start = "/api/v2/playback/start";
    private const string Settings = "/api/v2/settings/values/effective";
    private const string SettingsCapabilities = "/api/v2/settings/contract/capabilities";

    [Fact]
    public async Task FiveServerErrorsThenADecisionSendTheIdenticalBodySixTimes()
    {
        using var scope = new Scope();
        scope.Wire.Fail(Start, 500, 500, 500, 500, 500);

        var decision = await scope.StartAsync();

        Assert.NotNull(decision.PlaybackPlan);
        Assert.Equal(6, scope.Wire.Bodies(Start).Length);
        Assert.Single(scope.Wire.Bodies(Start).Distinct());
        Assert.Equal(new double[] { 0.5, 1, 2, 4, 5 }, scope.Clock.WaitSeconds);
        Assert.Single(scope.Wire.Bodies(Capabilities)); // The body is built once.
    }

    [Fact]
    public async Task TheSixthServerErrorEndsTheStart()
    {
        using var scope = new Scope();
        scope.Wire.Fail(Start, 500, 500, 500, 500, 500, 500);

        var error = await Assert.ThrowsAsync<ApiException>(() => scope.StartAsync());

        Assert.Equal(500, error.StatusCode);
        Assert.Equal(6, scope.Wire.Bodies(Start).Length);
        Assert.Equal(12.5, scope.Clock.WaitSeconds.Sum());
    }

    [Theory]
    [InlineData(502)]
    [InlineData(503)] // No Retry-After and no problem body, as a proxy answers.
    [InlineData(504)]
    public async Task AGatewayErrorIsAskedAgainUntilTheBudgetEnds(int status)
    {
        using var passing = new Scope();
        passing.Wire.Fail(Start, status, status);
        Assert.NotNull((await passing.StartAsync()).PlaybackPlan);
        Assert.Equal(3, passing.Wire.Bodies(Start).Length);

        using var lasting = new Scope();
        lasting.Wire.Fail(Start, Enumerable.Repeat(status, 40).ToArray());
        var error = await Assert.ThrowsAsync<ApiException>(() => lasting.StartAsync());
        Assert.Equal(status, error.StatusCode);
        Assert.InRange(lasting.Clock.WaitSeconds.Sum(), 55, 60);
        Assert.Single(lasting.Wire.Bodies(Start).Distinct());
    }

    [Fact]
    public async Task RetryAfterIsHonoredAndEndsTheStartAtOncePastTheBudget()
    {
        using var passing = new Scope();
        passing.Wire.Answers(Start).Enqueue(() => Problem(503, "dependency_unavailable", retryAfter: 7));
        Assert.NotNull((await passing.StartAsync()).PlaybackPlan);
        Assert.Equal(new double[] { 7 }, passing.Clock.WaitSeconds);

        using var late = new Scope();
        late.Wire.Answers(Start).Enqueue(() => Problem(503, "dependency_unavailable", retryAfter: 61));
        var error = await Assert.ThrowsAsync<ApiException>(() => late.StartAsync());
        Assert.Equal(503, error.StatusCode);
        Assert.Empty(late.Clock.WaitSeconds);
        Assert.Single(late.Wire.Bodies(Start));
    }

    [Theory]
    [InlineData(400)]
    [InlineData(404)]
    [InlineData(422)]
    [InlineData(429)]
    public async Task AClientErrorIsFinal(int status)
    {
        using var scope = new Scope();
        scope.Wire.Fail(Start, status);
        var error = await Assert.ThrowsAsync<ApiException>(() => scope.StartAsync());
        Assert.Equal(status, error.StatusCode);
        Assert.Single(scope.Wire.Bodies(Start));
        Assert.Empty(scope.Clock.WaitSeconds);
    }

    [Fact]
    public async Task AnUnreachableServerIsAskedAgainWithTheIdenticalBody()
    {
        using var scope = new Scope();
        for (var i = 0; i < 4; i++) scope.Wire.Answers(Start).Enqueue(() => throw new HttpRequestException("Connection refused."));
        Assert.NotNull((await scope.StartAsync()).PlaybackPlan);
        Assert.Equal(5, scope.Wire.Bodies(Start).Length);
        Assert.Single(scope.Wire.Bodies(Start).Distinct());
    }

    [Fact]
    public async Task AStartWithoutAnyAnswerEndsAsATimeoutAndNotAsACancellation()
    {
        using var scope = new Scope();
        scope.Wire.Hold = scope.Clock.ExpireRequest;
        var error = await Assert.ThrowsAsync<TimeoutException>(() => scope.StartAsync());
        Assert.DoesNotContain("cancel", error.Message, StringComparison.OrdinalIgnoreCase);
        // 45 seconds, a short wait, then what is left of the minute.
        Assert.Equal(2, scope.Wire.Bodies(Start).Length);
        Assert.Equal(new double[] { 45, 14.5 }, scope.Clock.ExpiredSeconds);
    }

    [Fact]
    public async Task CancelingDuringAWaitEndsTheStart()
    {
        using var scope = new Scope();
        using var viewer = new CancellationTokenSource();
        scope.Wire.Fail(Start, 503, 503, 503);
        scope.Clock.OnWait = viewer.Cancel;
        scope.Clock.HoldWaits = true;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => scope.StartAsync(viewer.Token).WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Single(scope.Wire.Bodies(Start));
    }

    [Theory]
    [InlineData("profile")]
    [InlineData("server")]
    [InlineData("logout")]
    public async Task AnIdentityChangeDuringAWaitSendsNothingMore(string change)
    {
        using var scope = new Scope();
        scope.Wire.Fail(Start, 503, 503, 503);
        scope.Clock.OnWait = () =>
        {
            if (change == "profile") scope.Client.SetProfile("other");
            else if (change == "server") scope.Client.SetBaseUrl("https://other.test");
            else scope.Client.ClearAuth();
        };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => scope.StartAsync());
        Assert.Single(scope.Wire.Bodies(Start));
    }

    [Fact]
    public async Task TheCapabilitiesReadInsideTheStartIsAskedAgain()
    {
        using var scope = new Scope();
        scope.Wire.Fail(Capabilities, 503, 500);
        Assert.NotNull((await scope.StartAsync()).PlaybackPlan);
        Assert.Equal(3, scope.Wire.Bodies(Capabilities).Length);
        Assert.Single(scope.Wire.Bodies(Start));
        Assert.Equal(new double[] { 0.5, 1 }, scope.Clock.WaitSeconds);
    }

    [Fact]
    public async Task AMissingCapabilitiesRouteIsFinal()
    {
        using var scope = new Scope();
        scope.Wire.Fail(Capabilities, 404);
        await Assert.ThrowsAsync<ApiException>(() => scope.StartAsync());
        Assert.Single(scope.Wire.Bodies(Capabilities));
        Assert.Empty(scope.Wire.Bodies(Start));
    }

    [Fact]
    public async Task TheReadsBeforeAPlayersStartShareItsRetries()
    {
        using var scope = new Scope();
        scope.Wire.Fail(Capabilities, 500, 500);
        scope.Wire.Fail(Settings, 503);
        scope.Wire.Fail(Start, 500, 500, 500, 500);

        // Six 500s in all: two for the capabilities, four for the start.
        var error = await Assert.ThrowsAsync<ApiException>(() => scope.Manager.StartSessionAsync(42));

        Assert.Equal(500, error.StatusCode);
        Assert.Equal(3, scope.Wire.Bodies(Capabilities).Length);
        Assert.Equal(4, scope.Wire.Bodies(Start).Length);
        Assert.Equal(new double[] { 0.5, 1, 2, 4, 5, 5 }, scope.Clock.WaitSeconds);
    }

    [Fact]
    public async Task ASecondStartWithTheSamePreparedReadsBeginsAgain()
    {
        using var scope = new Scope();
        var preferences = await scope.Manager.ResolveQualityPreferencesAsync();
        scope.Wire.Fail(Start, 500, 500, 500, 500, 500, 500, 500, 500, 500);
        await Assert.ThrowsAsync<ApiException>(() => scope.Manager.StartSessionAsync(42, preferences: preferences));

        var session = await scope.Manager.StartSessionAsync(42, preferences: preferences);

        Assert.Same(session, scope.Manager.CurrentSession);
        Assert.Equal(10, scope.Wire.Bodies(Start).Length);
        Assert.Equal(2, scope.Wire.Bodies(Start).Distinct().Count());
    }

    [Fact]
    public async Task APlayersStartSurvivesAnOutageOfEveryRead()
    {
        using var scope = new Scope();
        foreach (var path in new[] { Capabilities, Settings, Start }) scope.Wire.Fail(path, 503);
        var session = await scope.Manager.StartSessionAsync(42);
        Assert.Same(session, scope.Manager.CurrentSession);
        Assert.Single(scope.Wire.Bodies(Start).Distinct());
    }

    [Theory]
    [InlineData(Capabilities)]
    [InlineData(Settings)]
    public async Task ReconnectDuringReplacementPreparationRetiresOnlyTheRead(string path)
    {
        using var scope = new Scope();
        await scope.Manager.StartSessionAsync(42);
        scope.Wire.Fail(path, 503);
        scope.Clock.OnWait = () => Assert.True(scope.Client.TryInvalidateAccessContext(
            scope.Client.CaptureContext(), out _, transportCatchUp: true));

        var replacement = await scope.Manager.StartReplacementSessionAsync(42, 30);

        Assert.Same(replacement, scope.Manager.CurrentSession);
        Assert.Equal(2, scope.Wire.Bodies(Start).Length);
        Assert.Single(scope.Clock.WaitSeconds);
    }

    [Fact]
    public async Task RecapturingAScopedReadDoesNotGrantAnotherSixServerErrors()
    {
        using var scope = new Scope();
        var retry = new PlaybackStartRetryPolicy();
        scope.Wire.Fail(Capabilities, 500, 500, 500, 500, 500);
        scope.Clock.OnWait = () =>
        {
            if (scope.Clock.WaitSeconds.Length == 5)
                Assert.True(scope.Client.TryInvalidateAccessContext(scope.Client.CaptureContext(), out _, transportCatchUp: true));
        };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            scope.Manager.ResolveQualityPreferencesAsync(default, scope.Client.CaptureContext(), retry));
        scope.Wire.Fail(Capabilities, 500);
        var error = await Assert.ThrowsAsync<ApiException>(() =>
            scope.Manager.ResolveQualityPreferencesAsync(default, scope.Client.CaptureContext(), retry));
        Assert.Equal(500, error.StatusCode);
        Assert.Equal(12.5, scope.Clock.WaitSeconds.Sum());
        Assert.Empty(scope.Wire.Bodies(Start));
    }

    [Theory]
    [InlineData(Settings)]
    [InlineData(SettingsCapabilities)]
    public async Task SettingsOutageKeepsBufferingModeAndMeteredCap(string path)
    {
        using var scope = new Scope();
        scope.Manager.IsMeteredConnection = () => true;
        scope.Wire.Buffering = true;
        scope.Wire.Answers(path).Enqueue(() => Problem(503, retryAfter: 10));
        scope.Wire.Fail(path, 500);

        await scope.Manager.StartSessionAsync(42);

        Assert.Equal(new double[] { 10, 1 }, scope.Clock.WaitSeconds);
        Assert.Equal("always", scope.Manager.BufferingQualityMode);
        var body = Assert.Single(scope.Wire.Bodies(Start));
        Assert.Contains("\"bandwidth_cap_kbps\":4000", body);
        Assert.DoesNotContain("\"learned_limit\":\"ignore\"", body);
    }

    [Theory]
    [InlineData(Settings)]
    [InlineData(SettingsCapabilities)]
    public async Task SettingsCompatibilityDoesNotHideTheSixth500(string path)
    {
        using var scope = new Scope();
        scope.Manager.IsMeteredConnection = () => true;
        scope.Wire.Buffering = true;
        scope.Wire.Fail(path, 500, 500, 500, 500, 500, 500);
        var error = await Assert.ThrowsAsync<ApiException>(() => scope.Manager.StartSessionAsync(42));
        Assert.Equal(500, error.StatusCode);
        Assert.Equal(6, scope.Wire.Bodies(path).Length);
        Assert.Empty(scope.Wire.Bodies(Start));
    }

    [Theory]
    [InlineData(false, 3)]
    [InlineData(true, 2)]
    public async Task CanceledReplayCleanupIsBoundedAndDoesNotWaitOutLongRetryAfter(bool longWait, int expected)
    {
        using var scope = new Scope();
        using var viewer = new CancellationTokenSource();
        scope.Clock.OnWait = viewer.Cancel;
        scope.Wire.Answers(Start).Enqueue(() => throw new IOException("Lost START."));
        if (longWait) scope.Wire.Answers(Start).Enqueue(() => Problem(503, retryAfter: 30));
        scope.Wire.Answers(Start).Enqueue(() => throw new IOException("Still lost."));
        scope.Wire.Answers(Start).Enqueue(() => throw new IOException("Still lost."));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => scope.Playback.StartPlaybackV3Async(
            new() { FileId = 42, ProfileId = "fixture" }, CancellationToken.None, scope.Client.CaptureIdentityContext(), viewer.Token));

        Assert.Equal(expected, scope.Wire.Bodies(Start).Length);
        Assert.Single(scope.Wire.Bodies(Start).Distinct());
        Assert.DoesNotContain(30d, scope.Clock.WaitSeconds);
    }

    [Fact]
    public async Task LateTimerCannotDispatchAnotherStart()
    {
        using var scope = new Scope();
        scope.Wire.Answers(Start).Enqueue(() => Problem(503, retryAfter: 59));
        scope.Clock.OnWait = () => scope.Clock.Advance(TimeSpan.FromSeconds(1.1));
        await Assert.ThrowsAsync<TimeoutException>(() => scope.StartAsync());
        Assert.Single(scope.Wire.Bodies(Start));
    }

    [Theory]
    [InlineData(429, 1)]
    [InlineData(500, 6)]
    [InlineData(503, 2)]
    public async Task BrokenProblemBodyPreservesStatusAndRetryAfter(int status, int requests)
    {
        using var scope = new Scope();
        for (var i = 0; i < requests; i++)
            scope.Wire.Answers(Start).Enqueue(() =>
            {
                var response = new HttpResponseMessage((HttpStatusCode)status) { Content = new StreamContent(new BrokenStream()) };
                if (status == 503) response.Headers.RetryAfter = new(TimeSpan.FromSeconds(30));
                return response;
            });
        var error = await Assert.ThrowsAsync<ApiException>(() => scope.StartAsync());
        Assert.Equal(status, error.StatusCode);
        Assert.Equal(requests, scope.Wire.Bodies(Start).Length);
        if (status == 503) Assert.Equal(new double[] { 30 }, scope.Clock.WaitSeconds);
    }

    private sealed class BrokenStream : MemoryStream
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            => throw new IOException("Connection closed after headers.");
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => throw new IOException("Connection closed after headers.");
    }

    private static HttpResponseMessage Problem(int status, string? code = null, int? retryAfter = null)
    {
        var response = new HttpResponseMessage((HttpStatusCode)status)
        {
            Content = new StringContent(code == null ? "" :
                $$"""{"type":"https://siloserver.org/docs/api/v2/problems/{{code}}","status":{{status}},"detail":"Fixture."}""",
                Encoding.UTF8, "application/problem+json"),
        };
        if (retryAfter is { } seconds) response.Headers.RetryAfter = new(TimeSpan.FromSeconds(seconds));
        return response;
    }

    private sealed class Scope : IDisposable
    {
        private readonly HttpClient _http;
        private readonly AuthService _auth;
        public Wire Wire { get; } = new();
        public StartClock Clock { get; } = new();
        public SiloApiClient Client { get; }
        public PlaybackApi Playback { get; }
        public PlaybackManager Manager { get; }
        public Scope()
        {
            _http = new(Wire);
            Client = new(_http);
            Client.SetBaseUrl("https://example.test");
            Client.BeginAuthenticationSession("fixture-token");
            _auth = new(Client, new AuthApi(Client));
            _auth.SelectProfile("fixture", profile: new() { Id = "fixture" });
            Playback = new(Client) { StartRetryClock = Clock };
            Manager = new(Playback, new CatalogApi(Client), _auth, Client);
        }
        public Task<PlaybackDecisionResponseV3> StartAsync(CancellationToken ct = default)
            => Playback.StartPlaybackV3Async(new PlaybackStartRequestV3 { FileId = 42, ProfileId = "fixture" }, ct);
        public void Dispose() { Manager.Dispose(); _auth.Dispose(); _http.Dispose(); }
    }

    /// <summary>A wait passes at once and moves the clock; a request's own limit fires only on demand.</summary>
    internal sealed class StartClock : TimeProvider
    {
        private readonly object _gate = new();
        private readonly List<double> _waits = [];
        private readonly List<double> _expired = [];
        private (TimerCallback Callback, object? State, TimeSpan Due) _limit;
        private long _ticks;
        public Action? OnWait;
        public bool HoldWaits;
        public double[] WaitSeconds { get { lock (_gate) return [.. _waits]; } }
        public double[] ExpiredSeconds { get { lock (_gate) return [.. _expired]; } }
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Interlocked.Read(ref _ticks);
        public void Advance(TimeSpan extra) => Interlocked.Add(ref _ticks, extra.Ticks);
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            if (state is CancellationTokenSource)
            {
                lock (_gate) _limit = (callback, state, dueTime);
                return new InertTimer();
            }
            lock (_gate) _waits.Add(dueTime.TotalSeconds);
            OnWait?.Invoke();
            if (!HoldWaits)
            {
                Interlocked.Add(ref _ticks, dueTime.Ticks);
                ThreadPool.QueueUserWorkItem(_ => callback(state));
            }
            return new InertTimer();
        }
        public void ExpireRequest()
        {
            (TimerCallback Callback, object? State, TimeSpan Due) limit;
            lock (_gate) { limit = _limit; _expired.Add(limit.Due.TotalSeconds); }
            Interlocked.Add(ref _ticks, limit.Due.Ticks);
            limit.Callback(limit.State);
        }
        private sealed class InertTimer : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => true;
            public void Dispose() { }
            public ValueTask DisposeAsync() => default;
        }
    }

    private sealed class Wire : HttpMessageHandler
    {
        private readonly object _gate = new();
        private readonly List<(string Path, string Body)> _requests = [];
        private readonly Dictionary<string, Queue<Func<HttpResponseMessage>>> _answers = [];
        /// <summary>Set to leave every start unanswered.</summary>
        public Action? Hold;
        public bool Buffering;
        public Queue<Func<HttpResponseMessage>> Answers(string path)
        {
            lock (_gate) return _answers.TryGetValue(path, out var queue) ? queue : _answers[path] = new();
        }
        public void Fail(string path, params int[] statuses)
        {
            foreach (var status in statuses) Answers(path).Enqueue(() => Problem(status));
        }
        public string[] Bodies(string path) { lock (_gate) return _requests.Where(entry => entry.Path == path).Select(entry => entry.Body).ToArray(); }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            var body = request.Content == null ? "" : await request.Content.ReadAsStringAsync(ct);
            lock (_gate) _requests.Add((path, body));
            if (path == Start && Hold != null)
            {
                Hold();
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            }
            if (Answers(path).TryDequeue(out var answer)) return answer();
            return path switch
            {
                Capabilities when Buffering => Json("""{"allowed":true,"state":"available","installation_id":"fixture","protocol_versions":[3],"features":["buffering_quality_v1"]}"""),
                Capabilities => Json(Fixture("playback_capability_available")),
                SettingsCapabilities => Json("""{"api_version":1,"manifest_revision":30,"supports_batched_effective":true}"""),
                Settings when Buffering && request.RequestUri.Query.Contains("playback.buffering_quality_mode") =>
                    Json("""{"items":[{"key":"playback.buffering_quality_mode","value":"always"},{"key":"playback.cellular_max_bitrate_kbps","value":4000}]}"""),
                Start => Json(Fixture("playback_start_opaque_ids")),
                Settings => Json("""{"items":[]}"""),
                _ => Json("""{"outcome":"applied"}"""),
            };
        }
        private static string Fixture(string name) => File.ReadAllText(PlaybackConnectionTests.Find("PlaybackV2", name + ".json"));
        private static HttpResponseMessage Json(string value) => new(HttpStatusCode.OK) { Content = new StringContent(value, Encoding.UTF8, "application/json") };
    }
}
