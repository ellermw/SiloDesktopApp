using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Threading.Channels;
using System.Reflection;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Connections.Features;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Services;

namespace SiloPlayer.Tests;

public sealed class EventAccessTransportTests
{
    [Theory]
    [InlineData(503)]
    [InlineData(429)]
    public async Task RefusedTicketMintsBackOffWithJitter(int status)
    {
        await using var fixture = await Fixture.StartAsync();
        int[] expected = [750, 1500, 3000, 6000, 12000, 22500, 22500];
        fixture.RefuseTicket = ticket => ticket <= expected.Length ? (status, null) : null;
        var waits = CaptureReconnectWaits(fixture, jitter: 0.5);
        using var subscription = fixture.Events.Subscribe("notifications");
        foreach (var delay in expected)
            Assert.Equal(delay, await NextReconnectWaitAsync(waits));
        await fixture.NextAsync(TimeSpan.FromSeconds(20));
        Assert.Equal(expected.Length + 1, fixture.Tickets);
    }

    [Theory]
    [InlineData(429, "6", 6000, 6000)]
    [InlineData(503, "120", 60000, 60000)]
    [InlineData(503, "near-date", 10000, 20000)]
    [InlineData(429, "future-date", 60000, 60000)]
    [InlineData(503, "past-date", 500, 500)]
    public async Task RetryAfterIsAFloorForOnlyTheNextWait(int status, string header, int minMs, int maxMs)
    {
        await using var fixture = await Fixture.StartAsync();
        fixture.RefuseTicket = ticket => ticket switch
        {
            1 => (status, header switch
            {
                "near-date" => DateTimeOffset.UtcNow.AddSeconds(20).ToString("R"),
                "future-date" => DateTimeOffset.UtcNow.AddMinutes(5).ToString("R"),
                "past-date" => DateTimeOffset.UtcNow.AddMinutes(-5).ToString("R"),
                _ => header,
            }),
            2 => (status, null),
            _ => null,
        };
        var waits = CaptureReconnectWaits(fixture, jitter: 1);
        using var subscription = fixture.Events.Subscribe("notifications");
        Assert.InRange(await NextReconnectWaitAsync(waits), minMs, maxMs);
        Assert.Equal(1000, await NextReconnectWaitAsync(waits));
        await fixture.NextAsync(TimeSpan.FromSeconds(20));
    }

    [Fact]
    public async Task BackoffKeepsGrowingUntilASessionStaysHealthyAfterHello()
    {
        await using var fixture = await Fixture.StartAsync();
        fixture.RefuseTicket = ticket => ticket == 1 ? (503, null) : null;
        fixture.CloseFirstSocketBeforeHello = true;
        long clockTicks = 0;
        fixture.Events.MonotonicNow = () => DateTimeOffset.UnixEpoch.AddTicks(Volatile.Read(ref clockTicks));
        var waits = CaptureReconnectWaits(fixture, jitter: 0);
        using var subscription = fixture.Events.Subscribe("notifications");
        Assert.Equal(1000, await NextReconnectWaitAsync(waits));
        Assert.Equal(2000, await NextReconnectWaitAsync(waits));

        var connected = await fixture.NextAsync(TimeSpan.FromSeconds(20));
        await connected.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "just after hello", CancellationToken.None);
        Assert.Equal(4000, await NextReconnectWaitAsync(waits));

        connected = await fixture.NextAsync(TimeSpan.FromSeconds(20));
        Interlocked.Add(ref clockTicks, TimeSpan.FromSeconds(29).Ticks);
        await connected.CloseOutputAsync((WebSocketCloseStatus)1013, "try again later", CancellationToken.None);
        Assert.Equal(8000, await NextReconnectWaitAsync(waits));

        connected = await fixture.NextAsync(TimeSpan.FromSeconds(20));
        Interlocked.Add(ref clockTicks, TimeSpan.FromSeconds(30).Ticks);
        await connected.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "after a healthy session", CancellationToken.None);
        Assert.Equal(1000, await NextReconnectWaitAsync(waits));
        await fixture.NextAsync(TimeSpan.FromSeconds(20));
    }

    private static ChannelReader<double> CaptureReconnectWaits(Fixture fixture, double jitter)
    {
        var waits = Channel.CreateUnbounded<double>();
        fixture.Events.ReconnectJitter = () => jitter;
        fixture.Events.WaitForReconnectAsync = (delay, ct) => waits.Writer.WriteAsync(delay.TotalMilliseconds, ct).AsTask();
        return waits.Reader;
    }

    private static Task<double> NextReconnectWaitAsync(ChannelReader<double> waits) =>
        waits.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(20));

    [Fact]
    public async Task FailedTicketDoesNotStartTheConnectedInterval()
    {
        using var http = new HttpClient(new FailedTicketHandler());
        var api = new SiloApiClient(http);
        api.SetBaseUrl("https://connection-boundary.fixture.invalid");
        using var auth = new AuthService(api, new(api));
        auth.SetTokens("synthetic-access", "synthetic-refresh", 86400);
        auth.SelectProfile("synthetic-profile", "synthetic-proof");
        using var events = new EventChannelClient(api, auth);
        PrimeChannel(events);
        var opened = false;
        await Assert.ThrowsAsync<ApiException>(() => ConnectOnce(events, CancellationToken.None, () => opened = true));
        Assert.False(opened);
    }

    [Fact]
    public async Task ConnectedIntervalBeginsWithAnActuallyOpenSocket()
    {
        await using var fixture = await Fixture.StartAsync();
        PrimeChannel(fixture.Events);
        // A real loopback socket: leave room under full-suite load. The passing
        // path still ends as soon as the socket opens and stop is cancelled.
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var opened = new TaskCompletionSource<WebSocketState>(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancellationBoundary = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Events.StateChanged += state =>
        {
            // This event runs after the connection cancellation check and before
            // the first ReceiveAsync. Pin the formerly intermittent cleanup race.
            if (state != WebSocketState.Open) return;
            stop.Cancel();
            cancellationBoundary.TrySetResult();
        };
        var run = ConnectOnce(fixture.Events, stop.Token, () => opened.TrySetResult(fixture.Events.CurrentState));
        try
        {
            Assert.Equal(WebSocketState.Open, await opened.Task.WaitAsync(TimeSpan.FromSeconds(20)));
            await cancellationBoundary.Task.WaitAsync(TimeSpan.FromSeconds(20));
        }
        finally
        {
            stop.Cancel();
            // This private-method fixture bypasses the normal run-loop owner.
            // Cancellation between receive iterations leaves the socket open;
            // disposing the client supplies the normal Abort before awaiting it,
            // rather than waiting for this silent fixture peer's close handshake.
            fixture.Events.Dispose();
            try { await run.WaitAsync(TimeSpan.FromSeconds(20)); }
            catch (OperationCanceledException) { }
        }
    }

    private static void PrimeChannel(EventChannelClient events)
        => ((Dictionary<string, int>)typeof(EventChannelClient).GetField("_channelRefs", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(events)!)["notifications"] = 1;

    private static Task ConnectOnce(EventChannelClient events, CancellationToken ct, Action opened)
    {
        var method = typeof(EventChannelClient).GetMethod("ConnectAndRunOnce", BindingFlags.Instance | BindingFlags.NonPublic)!;
        return (Task)method.Invoke(events, [ct, false, opened, null])!;
    }

    private sealed class FailedTicketHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
                { Content = new StringContent("Synthetic ticket unavailable") });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ACancelledTicketMintBacksOffAndRetriesInsteadOfEndingTheLoop(bool bareCancellation)
    {
        var handler = new CancellingTicketHandler(bareCancellation);
        // HttpClient.Timeout throws a TaskCanceledException while the loop's own token is live.
        using var http = new HttpClient(handler) { Timeout = TimeSpan.FromMilliseconds(200) };
        var api = new SiloApiClient(http);
        api.SetBaseUrl("https://ticket-timeout.fixture.invalid");
        using var auth = new AuthService(api, new(api));
        auth.SetTokens("synthetic-access", "synthetic-refresh", 86400);
        auth.SetCurrentUser(new() { Id = "account", Role = "admin" });
        auth.SelectProfile("synthetic-profile", "synthetic-proof");
        using var events = new EventChannelClient(api, auth) { ReconnectJitter = static () => 0 };
        using var subscription = events.Subscribe("notifications");
        // Either cancellation leaves the run-loop token live. The first
        // retry must wait through the backoff rather than loop immediately.
        for (var i = 0; i < 1000 && Volatile.Read(ref handler.Tickets) < 2; i++) await Task.Delay(10);
        Assert.True(Volatile.Read(ref handler.Tickets) >= 2, "A cancelled ticket mint ended the events run loop.");
        var gap = await handler.SecondAttemptGap.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(gap >= TimeSpan.FromMilliseconds(850), $"The retry bypassed backoff after {gap.TotalMilliseconds:F0} ms.");
        var run = (Task?)typeof(EventChannelClient).GetField("_runTask", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(events);
        Assert.False(run!.IsCompleted);
    }

    private sealed class CancellingTicketHandler(bool bareCancellation) : HttpMessageHandler
    {
        internal int Tickets;
        internal readonly TaskCompletionSource<TimeSpan> SecondAttemptGap = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private long _firstAttempt;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri?.AbsolutePath == "/api/v2/events/ws-ticket")
            {
                var attempt = Interlocked.Increment(ref Tickets);
                if (attempt == 1) _firstAttempt = System.Diagnostics.Stopwatch.GetTimestamp();
                else if (attempt == 2) SecondAttemptGap.TrySetResult(System.Diagnostics.Stopwatch.GetElapsedTime(_firstAttempt));
                if (bareCancellation) throw new OperationCanceledException("Synthetic bare ticket cancellation.");
            }
            await Task.Delay(Timeout.Infinite, cancellationToken);
            throw new InvalidOperationException("unreachable");
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AccessCloseReticketsImmediatelyAndRefreshesExactlyOnce(bool sendFrame)
    {
        await using var fixture = await Fixture.StartAsync();
        using var subscription = fixture.Events.Subscribe("notifications");
        var first = await fixture.NextAsync();
        await Send(first, "{\"type\":\"snapshot\",\"channel\":\"notifications\",\"data\":{\"unread\":7}}");
        await Until(() => fixture.Events.TryGetLatestSnapshot("notifications", out _));
        var prior = fixture.Api.CaptureContext();
        var invalidations = 0;
        fixture.Events.AccessChanged += _ => Interlocked.Increment(ref invalidations);
        if (sendFrame) await Send(first, "{\"type\":\"access_changed\"}");
        await first.CloseOutputAsync((WebSocketCloseStatus)4001, "fixture access changed", CancellationToken.None);
        await fixture.NextAsync();
        await Until(() => fixture.Auth.CurrentUser?.Role == "user");
        Assert.Equal(2, fixture.Tickets);
        Assert.Equal(1, fixture.AccountReads);
        Assert.Equal(1, invalidations);
        Assert.False(fixture.Api.IsCurrentContext(prior));
        Assert.Equal(prior.AccessGeneration + 1, fixture.Api.CaptureContext().AccessGeneration);
        Assert.False(fixture.Events.TryGetLatestSnapshot("notifications", out _));
        Assert.Equal("profile", fixture.Auth.SelectedProfileId);
    }

    [Fact]
    public async Task TransportLossCatchesUpButAnIntentionalSubscriptionRebindDoesNotReloadTheApp()
    {
        await using var fixture = await Fixture.StartAsync();
        fixture.Events.QuickReconnectWindow = TimeSpan.Zero; // this reconnect is a catch-up, however long the socket held
        using var subscription = fixture.Events.Subscribe("notifications");
        var first = await fixture.NextAsync();
        var prior = fixture.Api.CaptureContext();
        var invalidations = 0;
        var catchUps = 0;
        typeof(EventChannelClient).GetEvent("ReadCatchUpRequested")?.AddEventHandler(fixture.Events,
            (Action<ApiRequestContext>)(_ => Interlocked.Increment(ref catchUps)));
        fixture.Events.AccessChanged += _ => Interlocked.Increment(ref invalidations);
        await first.CloseOutputAsync(WebSocketCloseStatus.EndpointUnavailable, "fixture transport restart", CancellationToken.None);
        await fixture.NextAsync();
        await Until(() => fixture.AccountReads == 1);
        Assert.Equal(0, invalidations);
        Assert.Equal(1, catchUps);
        Assert.False(fixture.Api.IsCurrentContext(prior));
        Assert.Equal(prior.AccessGeneration, fixture.Api.CaptureContext().AccessGeneration);
        // An intentional channel change rebinds the open socket in place: no new
        // socket, no catch-up and no app reload.
        using var extra = fixture.Events.Subscribe("history_import");
        await Task.Delay(100);
        Assert.Equal(2, fixture.Tickets);
        Assert.Equal(0, invalidations);
        Assert.Equal(1, catchUps);
        Assert.Equal(1, fixture.AccountReads);
    }

    [Fact]
    public async Task ChannelChangeDuringTransportBackoffStillCatchesUpOnce()
    {
        await using var fixture = await Fixture.StartAsync();
        using var subscription = fixture.Events.Subscribe("notifications");
        var first = await fixture.NextAsync();
        var prior = fixture.Api.CaptureContext();
        var invalidations = 0;
        var catchUps = 0;
        fixture.Events.ReadCatchUpRequested += _ => Interlocked.Increment(ref catchUps);
        fixture.Events.AccessChanged += _ => Interlocked.Increment(ref invalidations);
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Events.StateChanged += state => { if (state == WebSocketState.Closed) closed.TrySetResult(); };
        await first.CloseOutputAsync(WebSocketCloseStatus.EndpointUnavailable, "fixture transport restart", CancellationToken.None);
        await closed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        // No socket to rebind during backoff: this replaces the run loop.
        using var extra = fixture.Events.Subscribe("history_import");
        await fixture.NextAsync();
        await Until(() => catchUps == 1 && fixture.AccountReads == 1);
        await Task.Delay(100);
        Assert.Equal(1, catchUps);
        Assert.Equal(0, invalidations);
        Assert.False(fixture.Api.IsCurrentContext(prior));
        Assert.Equal(prior.AccessGeneration, fixture.Api.CaptureContext().AccessGeneration);
    }

    // Use a 3 s announced lifetime, timed on the wall clock like production. Close frames allow
    // 1 s of timer skew; receive errors may borrow only the measured upgrade duration.
    private static async Task<Fixture> PlannedLifetimeFixtureAsync(int? lifetimeSeconds = 3)
    {
        var fixture = await Fixture.StartAsync();
        fixture.LifetimeSeconds = lifetimeSeconds;
        fixture.Events.PlannedEndEarly = fixture.Events.PlannedEndLate = TimeSpan.FromSeconds(1);
        return fixture;
    }

    [Fact]
    public async Task ThePlannedFiveMinuteCloseReconnectsWithoutReloadingTheApp()
    {
        await using var fixture = await PlannedLifetimeFixtureAsync();
        var waits = CaptureReconnectWaits(fixture, jitter: 0);
        using var subscription = fixture.Events.Subscribe("notifications");
        var socket = await fixture.NextAsync();
        var catchUps = 0; var invalidations = 0;
        fixture.Events.ReadCatchUpRequested += _ => Interlocked.Increment(ref catchUps);
        fixture.Events.AccessChanged += _ => Interlocked.Increment(ref invalidations);
        var context = fixture.Api.CaptureContext();
        // Exercise an abort without a close handshake, then a normal close frame.
        foreach (var normalClose in new[] { false, true })
        {
            await Task.Delay(TimeSpan.FromSeconds(3));
            if (normalClose) await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "lifetime", CancellationToken.None);
            else socket.Abort();
            socket = await fixture.NextAsync(TimeSpan.FromSeconds(10));
        }
        await Task.Delay(200);
        Assert.Equal(0, catchUps);
        Assert.Equal(0, invalidations);
        Assert.Equal(0, fixture.AccountReads);
        Assert.True(fixture.Api.IsCurrentContext(context), "A planned reconnect retired the app's reads.");
        Assert.Equal(3, fixture.Tickets);
        Assert.False(waits.TryRead(out _), "A planned end waited for ordinary reconnect backoff.");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task APlannedFinOrStatuslessCloseReconnectsWithoutReloading(bool tcpFin)
    {
        await using var fixture = await PlannedLifetimeFixtureAsync();
        // Start the lifetime on the server before accepting the upgrade, not after NextAsync's
        // hello/subscribe round trip. Hold the upgrade response so the old client-side clock
        // would deterministically measure less than the announced lifetime.
        fixture.EndAtLifetime = true;
        fixture.UpgradeDelay = TimeSpan.FromMilliseconds(500);
        fixture.LifetimeCloseStatus = tcpFin ? null : WebSocketCloseStatus.Empty;
        using var subscription = fixture.Events.Subscribe("notifications");
        await fixture.NextAsync();
        var catchUps = 0; var invalidations = 0;
        fixture.Events.ReadCatchUpRequested += _ => Interlocked.Increment(ref catchUps);
        fixture.Events.AccessChanged += _ => Interlocked.Increment(ref invalidations);
        var context = fixture.Api.CaptureContext();
        await fixture.NextAsync(TimeSpan.FromSeconds(10));
        await Task.Delay(200);
        Assert.Equal(0, catchUps);
        Assert.Equal(0, invalidations);
        Assert.Equal(0, fixture.AccountReads);
        Assert.True(fixture.Api.IsCurrentContext(context));
        Assert.Equal(2, fixture.Tickets);
    }

    // Since official #4556 (f31842a6f) the server ends the lifetime with close 4003 lifetime_ended instead
    // of dropping the connection. The app treated that code as a loss: it waited its 1 s backoff and then
    // retired every page's reads and rebuilt the open page every five minutes.
    [Fact]
    public async Task TheServersLifetimeEndedCloseReconnectsWithoutReloadingTheApp()
    {
        await using var fixture = await PlannedLifetimeFixtureAsync();
        fixture.EndAtLifetime = true;
        fixture.LifetimeCloseStatus = (WebSocketCloseStatus)4003;
        using var subscription = fixture.Events.Subscribe("notifications");
        await fixture.NextAsync();
        var catchUps = 0; var invalidations = 0;
        fixture.Events.ReadCatchUpRequested += _ => Interlocked.Increment(ref catchUps);
        fixture.Events.AccessChanged += _ => Interlocked.Increment(ref invalidations);
        var context = fixture.Api.CaptureContext();
        await fixture.NextAsync(TimeSpan.FromSeconds(10));
        await Task.Delay(200);
        Assert.Equal(0, catchUps);
        Assert.Equal(0, invalidations);
        Assert.Equal(0, fixture.AccountReads);
        Assert.True(fixture.Api.IsCurrentContext(context), "The server's lifetime_ended close retired the app's reads.");
        Assert.Equal(2, fixture.Tickets);
    }

    // 4002 credential_invalid: the login session, account or profile is gone. Like the WebUI events client,
    // ask for the account at once (a revoked session fails it and signs out) and do not mint another
    // ticket with the same credential straight away.
    [Fact]
    public async Task ACredentialInvalidCloseRefreshesTheAccountAndDoesNotReticketAtOnce()
    {
        await using var fixture = await Fixture.StartAsync();
        fixture.Events.CredentialInvalidRetryDelay = TimeSpan.FromSeconds(3);
        using var subscription = fixture.Events.Subscribe("notifications");
        var first = await fixture.NextAsync();
        var invalidations = 0;
        fixture.Events.AccessChanged += _ => Interlocked.Increment(ref invalidations);
        var closed = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Events.StateChanged += state =>
        {
            if (state == WebSocketState.Closed) closed.TrySetResult(System.Diagnostics.Stopwatch.GetTimestamp());
        };
        await first.CloseOutputAsync((WebSocketCloseStatus)RealtimeCloseCodes.CredentialInvalid, "credential_invalid", CancellationToken.None);
        var closedAt = await closed.Task.WaitAsync(TimeSpan.FromSeconds(10));
        // Measure at ticket receipt, not when the test resumes or the next socket opens.
        var secondTicket = await fixture.SecondTicket.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(1, secondTicket.AccountReads);
        Assert.True(System.Diagnostics.Stopwatch.GetElapsedTime(closedAt, secondTicket.ReceivedAt) >= TimeSpan.FromSeconds(2.9),
            "The channel minted a new ticket with the invalid credential before its wait.");
        await fixture.NextAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(0, invalidations);
    }

    // 4004 authority_unavailable: nothing is known to have changed, but the server could not check.
    // Reconnect with backoff (the WebUI waits 5 s) instead of the 1 s transport retry.
    [Fact]
    public async Task AnAuthorityUnavailableCloseBacksOffBeforeTheNextTicket()
    {
        await using var fixture = await Fixture.StartAsync();
        fixture.Events.AuthorityUnavailableRetryDelay = TimeSpan.FromSeconds(3);
        using var subscription = fixture.Events.Subscribe("notifications");
        var first = await fixture.NextAsync();
        var closedAt = System.Diagnostics.Stopwatch.GetTimestamp();
        await first.CloseOutputAsync((WebSocketCloseStatus)RealtimeCloseCodes.AuthorityUnavailable, "authority_unavailable", CancellationToken.None);
        await Task.Delay(TimeSpan.FromSeconds(2));
        Assert.Equal(1, fixture.Tickets);
        Assert.Equal(0, fixture.AccountReads);
        await fixture.NextAsync(TimeSpan.FromSeconds(10));
        Assert.True(System.Diagnostics.Stopwatch.GetElapsedTime(closedAt) >= TimeSpan.FromSeconds(2.9),
            "The channel reconnected before the authority_unavailable wait.");
    }

    [Theory]
    [InlineData(true, false, null, 292, false)]
    [InlineData(true, false, null, 299.9, false)]
    [InlineData(true, false, null, 300, true)]
    [InlineData(true, false, null, 306, false)]
    [InlineData(false, true, null, 300, true)]
    [InlineData(false, true, 1005, 300, true)]
    [InlineData(false, true, 1000, 300, true)]
    [InlineData(false, true, 1001, 300, true)]
    [InlineData(false, true, 1001, 306, false)]
    [InlineData(false, true, 1012, 300, false)]
    [InlineData(false, true, 1013, 300, false)]
    [InlineData(false, true, 4001, 300, false)]
    [InlineData(false, false, null, 300, false)]
    // The v2 close codes (official socket_close.go). Only 4003 lifetime_ended names the planned end,
    // and only at the announced lifetime: before it (the access token expired first) or after it
    // (a slept or stalled client) still catches up. Close frames get 15 s of tolerance here, so
    // "before" is 240 s.
    [InlineData(false, true, 4001, 240, false)]
    [InlineData(false, true, 4001, 306, false)]
    [InlineData(false, true, 4002, 240, false)]
    [InlineData(false, true, 4002, 300, false)]
    [InlineData(false, true, 4002, 306, false)]
    [InlineData(false, true, 4003, 240, false)]
    [InlineData(false, true, 4003, 300, true)]
    [InlineData(false, true, 4003, 306, false)]
    [InlineData(false, true, 4004, 240, false)]
    [InlineData(false, true, 4004, 300, false)]
    [InlineData(false, true, 4004, 306, false)]
    public async Task PlannedEndRequiresTheAnnouncedLifetimeForReceiveErrors(
        bool abrupt, bool closeReceived, int? closeCode, double heldSeconds, bool expected)
    {
        await using var fixture = await Fixture.StartAsync();
        // Pin the reported 292/300 s regression without a timing-sensitive five-minute wait.
        fixture.Events.PlannedEndEarly = TimeSpan.FromSeconds(15);
        var recordType = typeof(EventChannelClient).GetNestedType("ConnectionRecord", BindingFlags.NonPublic)!;
        var started = DateTimeOffset.UnixEpoch;
        var record = Activator.CreateInstance(recordType, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
            null, [started, (int?)300], null)!;
        recordType.GetProperty("EndedAt", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(record, started.AddSeconds(heldSeconds));
        recordType.GetProperty("Abrupt", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(record, abrupt);
        recordType.GetProperty("CloseReceived", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(record, closeReceived);
        recordType.GetProperty("CloseCode", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(record, closeCode);
        var method = typeof(EventChannelClient).GetMethod("IsPlannedEnd", BindingFlags.Instance | BindingFlags.NonPublic)!;
        object?[] arguments = [record, null];
        Assert.Equal(expected, (bool)method.Invoke(fixture.Events, arguments)!);
    }

    [Theory]
    [InlineData(292, 0.2, false)]
    [InlineData(299.7, 0.2, false)]
    [InlineData(299.9, 0.2, true)]
    [InlineData(300, 0.2, true)]
    [InlineData(306, 0.2, false)]
    public async Task ReceiveErrorToleranceIsLimitedToTheMeasuredUpgrade(double heldSeconds, double upgradeSeconds, bool expected)
    {
        await using var fixture = await Fixture.StartAsync();
        fixture.Events.PlannedEndEarly = TimeSpan.FromSeconds(15);
        var recordType = typeof(EventChannelClient).GetNestedType("ConnectionRecord", BindingFlags.NonPublic)!;
        var connected = DateTimeOffset.UnixEpoch;
        var record = Activator.CreateInstance(recordType, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
            null, [connected, (int?)300], null)!;
        recordType.GetProperty("ConnectStartedAt", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(record, connected.AddSeconds(-upgradeSeconds));
        recordType.GetProperty("EndedAt", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(record, connected.AddSeconds(heldSeconds));
        recordType.GetProperty("Abrupt", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(record, true);
        var method = typeof(EventChannelClient).GetMethod("IsPlannedEnd", BindingFlags.Instance | BindingFlags.NonPublic)!;
        object?[] arguments = [record, null];
        Assert.Equal(expected, (bool)method.Invoke(fixture.Events, arguments)!);
    }

    [Fact]
    public async Task AChannelChangeWhileDisconnectedPreservesTransportCatchUp()
    {
        await using var fixture = await Fixture.StartAsync();
        using var subscription = fixture.Events.Subscribe("notifications");
        var first = await fixture.NextAsync();
        var prior = fixture.Api.CaptureContext();
        var catchUps = 0; var invalidations = 0;
        fixture.Events.ReadCatchUpRequested += _ => Interlocked.Increment(ref catchUps);
        fixture.Events.AccessChanged += _ => Interlocked.Increment(ref invalidations);
        IDisposable? extra = null;
        var changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Events.StateChanged += state =>
        {
            if (state != WebSocketState.Closed || changed.Task.IsCompleted) return;
            // Cleanup has cleared _ws, but the transport recovery loop is still active.
            // Change channels synchronously here so it cannot race the next connection.
            extra = fixture.Events.Subscribe("catalog");
            changed.TrySetResult();
        };
        try
        {
            await first.CloseOutputAsync((WebSocketCloseStatus)1013, "fixture transport loss", CancellationToken.None);
            await changed.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await fixture.NextAsync();
            await Until(() => fixture.AccountReads == 1);
            await Task.Delay(200);
            Assert.Equal(1, catchUps);
            Assert.Equal(0, invalidations);
            Assert.Equal(1, fixture.AccountReads);
            Assert.Equal(2, fixture.Tickets);
            Assert.False(fixture.Api.IsCurrentContext(prior));
        }
        finally { extra?.Dispose(); }
    }

    [Fact]
    public async Task ATokenRefreshWhileDisconnectedPreservesTransportCatchUp()
    {
        await using var fixture = await Fixture.StartAsync();
        using var subscription = fixture.Events.Subscribe("notifications");
        var first = await fixture.NextAsync();
        var prior = fixture.Api.CaptureContext();
        var catchUps = 0; var invalidations = 0;
        fixture.Events.ReadCatchUpRequested += _ => Interlocked.Increment(ref catchUps);
        fixture.Events.AccessChanged += _ => Interlocked.Increment(ref invalidations);
        var refreshed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Events.StateChanged += state =>
        {
            if (state != WebSocketState.Closed || refreshed.Task.IsCompleted) return;
            // The socket is gone and the loop is about to back off: the scheduled token
            // rotation falls due now and replaces the loop.
            typeof(EventChannelClient).GetMethod("OnTokenRefreshed", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(fixture.Events, null);
            refreshed.TrySetResult();
        };
        await first.CloseOutputAsync((WebSocketCloseStatus)1013, "fixture transport loss", CancellationToken.None);
        await refreshed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await fixture.NextAsync();
        await Until(() => fixture.AccountReads == 1);
        await Task.Delay(200);
        Assert.Equal(1, catchUps);
        Assert.Equal(0, invalidations);
        Assert.Equal(1, fixture.AccountReads);
        Assert.Equal(2, fixture.Tickets);
        Assert.False(fixture.Api.IsCurrentContext(prior));
    }

    // Anything that cannot be proven to be the planned end still catches up once: missed events and access
    // changes are possible there (the P1 on PR #113: a slept laptop or a silently dropped socket).
    [Theory]
    [InlineData("ended-early")]      // the server failed or the network dropped before the lifetime
    [InlineData("noticed-late")]     // sleep or a silent drop noticed long after the lifetime
    [InlineData("service-restart")]  // close 1012 at the lifetime
    [InlineData("try-again-later")]  // close 1013 at the lifetime
    [InlineData("slow-reconnect")]   // planned end, but more than 5 s without a connection
    [InlineData("no-lifetime")]      // the ticket announces no lifetime
    [InlineData("lifetime-ended-early")] // close 4003 before the lifetime: the access token expired first
    [InlineData("lifetime-ended-late")]  // close 4003 read long after the lifetime (a slept client)
    public async Task AnEndThatIsNotTheProvenPlannedOneStillCatchesUpOnce(string kind)
    {
        await using var fixture = await PlannedLifetimeFixtureAsync(kind == "no-lifetime" ? null : 3);
        using var subscription = fixture.Events.Subscribe("notifications");
        var socket = await fixture.NextAsync();
        var catchUps = 0;
        fixture.Events.ReadCatchUpRequested += _ => Interlocked.Increment(ref catchUps);
        var context = fixture.Api.CaptureContext();
        await Task.Delay(TimeSpan.FromSeconds(kind switch
        {
            "ended-early" or "lifetime-ended-early" => 1,
            "noticed-late" or "lifetime-ended-late" => 5.5,
            _ => 3,
        }));
        if (kind == "slow-reconnect") fixture.TicketDelay = EventChannelClient.DefaultQuickReconnectWindow + TimeSpan.FromSeconds(1);
        if (kind is "service-restart" or "try-again-later")
            await socket.CloseOutputAsync((WebSocketCloseStatus)(kind == "service-restart" ? 1012 : 1013), "fixture", CancellationToken.None);
        else if (kind is "lifetime-ended-early" or "lifetime-ended-late")
            await socket.CloseOutputAsync((WebSocketCloseStatus)4003, "lifetime_ended", CancellationToken.None);
        else socket.Abort();
        await fixture.NextAsync(TimeSpan.FromSeconds(20));
        await Until(() => Volatile.Read(ref catchUps) == 1);
        await Until(() => fixture.AccountReads == 1);
        Assert.False(fixture.Api.IsCurrentContext(context));
    }

    private static Task Send(WebSocket socket, string json) => socket.SendAsync(new ArraySegment<byte>(Encoding.UTF8.GetBytes(json)), WebSocketMessageType.Text, true, CancellationToken.None);

    [Theory]
    [InlineData(1013)]
    [InlineData(4001)]
    public async Task EventSocketReconnectKeepsActivePlaybackProgressAlive(int closeCode)
    {
        await using var fixture = await Fixture.StartAsync();
        fixture.Events.QuickReconnectWindow = TimeSpan.Zero; // this reconnect is a catch-up, however long the socket held
        using var subscription = fixture.Events.Subscribe("notifications");
        var first = await fixture.NextAsync();
        using var manager = new PlaybackManager(new(fixture.Api), new(fixture.Api), fixture.Auth, fixture.Api);
        var reconnect = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        manager.ProgressReportingFailed += message => reconnect.TrySetResult(message);
        await manager.StartSessionAsync(42, forceStartPosition: true);
        var session = manager.SessionId;
        manager.UpdatePosition(123, false);
        var oldReads = fixture.Api.CaptureContext();
        await first.CloseOutputAsync((WebSocketCloseStatus)closeCode, "fixture reconnect", CancellationToken.None);
        await fixture.NextAsync();
        await Until(() => fixture.AccountReads == 1);
        Assert.False(fixture.Api.IsCurrentContext(oldReads)); // Browse reads still retire.
        // Accelerate the actual production keepalive callback, preserving its three-failure policy.
        var timer = (ITimer)typeof(PlaybackManager).GetField("_progressTimer", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(manager)!;
        var before = fixture.ProgressReads;
        timer.Change(TimeSpan.Zero, TimeSpan.FromMilliseconds(20));
        await Until(() => reconnect.Task.IsCompleted || fixture.ProgressReads >= before + 3);
        Assert.False(reconnect.Task.IsCompleted, reconnect.Task.IsCompleted ? await reconnect.Task : null);
        Assert.Equal(session, manager.SessionId);
        Assert.Equal(1, fixture.PlaybackStarts);
        await manager.StopSessionAsync(123, false);
        Assert.Equal(1, fixture.PlaybackStops);
    }
    private static async Task Until(Func<bool> ready)
    { for (var i = 0; i < 200 && !ready(); i++) await Task.Delay(10); Assert.True(ready()); }

    private sealed class Fixture : IAsyncDisposable
    {
        private readonly WebApplication _app;
        private readonly HttpClient _http = new();
        private readonly CancellationTokenSource _stop = new();
        private readonly Channel<WebSocket> _sockets = Channel.CreateUnbounded<WebSocket>();
        private readonly ConcurrentDictionary<WebSocket, Socket> _transportSockets = new();
        internal int Tickets, AccountReads, ProgressReads, PlaybackStarts, PlaybackStops;
        internal readonly TaskCompletionSource<(long ReceivedAt, int AccountReads)> SecondTicket = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TimeSpan TicketDelay, UpgradeDelay;
        internal Func<int, (int Status, string? RetryAfter)?>? RefuseTicket;
        internal bool CloseFirstSocketBeforeHello;
        private int _socketCount;
        internal int? LifetimeSeconds;
        internal bool EndAtLifetime;
        internal WebSocketCloseStatus? LifetimeCloseStatus;
        internal SiloApiClient Api { get; private set; } = null!;
        internal AuthService Auth { get; private set; } = null!;
        internal EventChannelClient Events { get; private set; } = null!;
        private Fixture(WebApplication app) => _app = app;
        internal static async Task<Fixture> StartAsync()
        {
            var builder = WebApplication.CreateBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
            var fixture = new Fixture(builder.Build());
            fixture._app.UseWebSockets();
            fixture._app.Run(async context =>
            {
                string? playbackFixture = context.Request.Path.Value switch
                {
                    "/api/v2/playback/capabilities" => "playback_capability_available",
                    "/api/v2/playback/start" => "playback_start_opaque_ids",
                    var path when path?.EndsWith("/progress") == true => "playback_progress_applied",
                    var path when path?.StartsWith("/api/v2/playback/") == true && context.Request.Method == "DELETE" => "playback_stop_completed",
                    _ => null
                };
                if (playbackFixture != null)
                {
                    if (playbackFixture == "playback_start_opaque_ids") Interlocked.Increment(ref fixture.PlaybackStarts);
                    if (playbackFixture == "playback_progress_applied") Interlocked.Increment(ref fixture.ProgressReads);
                    if (playbackFixture == "playback_stop_completed") Interlocked.Increment(ref fixture.PlaybackStops);
                    var dir = new DirectoryInfo(AppContext.BaseDirectory);
                    while (dir != null && !File.Exists(Path.Combine(dir.FullName, "SiloPlayer.sln"))) dir = dir.Parent;
                    context.Response.ContentType = "application/json";
                    await context.Response.WriteAsync(File.ReadAllText(Path.Combine(dir!.FullName, "tests", "SiloPlayer.Tests", "Fixtures", "PlaybackV2", playbackFixture + ".json")));
                    return;
                }
                if (context.Request.Path == "/api/v2/events/ws-ticket")
                {
                    var ticketNumber = Interlocked.Increment(ref fixture.Tickets);
                    if (ticketNumber == 2)
                        fixture.SecondTicket.TrySetResult((System.Diagnostics.Stopwatch.GetTimestamp(), Volatile.Read(ref fixture.AccountReads)));
                    if (fixture.RefuseTicket?.Invoke(ticketNumber) is { } refusal)
                    {
                        context.Response.StatusCode = refusal.Status;
                        if (refusal.RetryAfter is { } retryAfter) context.Response.Headers.RetryAfter = retryAfter;
                        return;
                    }
                    if (fixture.TicketDelay > TimeSpan.Zero) await Task.Delay(fixture.TicketDelay);
                    await context.Response.WriteAsync("{\"ticket\":\"isolated-fixture\",\"protocol\":\"silo.events.v2\"" + (fixture.LifetimeSeconds is int lifetime ? $",\"max_connection_seconds\":{lifetime}" : "") + "}");
                    return;
                }
                if (context.Request.Path == "/api/v2/account/me")
                { Interlocked.Increment(ref fixture.AccountReads); await context.Response.WriteAsync("{\"id\":\"account\",\"username\":\"Fixture\",\"role\":\"user\"}"); return; }
                if (context.Request.Path != "/api/v2/events/ws" || !context.WebSockets.IsWebSocketRequest)
                { context.Response.StatusCode = 404; return; }
                // The server lifetime starts at accept, before its response reaches the client.
                var lifetimeEnd = fixture.EndAtLifetime && fixture.LifetimeSeconds is int lifetimeSeconds
                    ? Task.Delay(TimeSpan.FromSeconds(lifetimeSeconds), fixture._stop.Token) : null;
                if (fixture.UpgradeDelay > TimeSpan.Zero)
                    context.Response.OnStarting(() => Task.Delay(fixture.UpgradeDelay, fixture._stop.Token));
                using var socket = await context.WebSockets.AcceptWebSocketAsync("silo.events.v2");
                if (context.Features.Get<IConnectionSocketFeature>() is { } transport)
                    fixture._transportSockets[socket] = transport.Socket;
                try
                {
                    if (fixture.CloseFirstSocketBeforeHello && Interlocked.Increment(ref fixture._socketCount) == 1)
                    {
                        await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "before hello", fixture._stop.Token);
                        return;
                    }
                    await Send(socket, "{\"type\":\"hello\",\"connection_id\":\"fixture\"}");
                    var buffer = new byte[4096];
                    await socket.ReceiveAsync(buffer, fixture._stop.Token);
                    await Send(socket, "{\"type\":\"subscribed\",\"rejected\":[]}");
                    await fixture._sockets.Writer.WriteAsync(socket);
                    if (lifetimeEnd != null)
                    {
                        await lifetimeEnd;
                        if (fixture.LifetimeCloseStatus is { } closeStatus)
                            await socket.CloseOutputAsync(closeStatus, null, fixture._stop.Token);
                        else fixture.CloseTransportWithFin(socket);
                    }
                    await Task.Delay(Timeout.Infinite, fixture._stop.Token);
                }
                catch (OperationCanceledException) { }
                catch (WebSocketException) { }
            });
            await fixture._app.StartAsync();
            var address = fixture._app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            fixture.Api = new(fixture._http); fixture.Api.SetBaseUrl(address);
            fixture.Auth = new(fixture.Api, new(fixture.Api));
            fixture.Auth.SetTokens("isolated-token", "isolated-refresh", 86400);
            fixture.Auth.SetCurrentUser(new() { Id = "account", Role = "admin" });
            fixture.Auth.SelectProfile("profile", "isolated-pin");
            fixture.Events = new(fixture.Api, fixture.Auth);
            return fixture;
        }
        internal Task<WebSocket> NextAsync(TimeSpan? wait = null) => _sockets.Reader.ReadAsync().AsTask().WaitAsync(wait ?? TimeSpan.FromSeconds(5));
        internal void CloseTransportWithFin(WebSocket socket)
        {
            Assert.True(_transportSockets.TryGetValue(socket, out var transport), "Kestrel did not expose its TCP socket.");
            // Send a real TCP FIN, not a WebSocket close frame or an Abort/RST.
            transport!.Shutdown(SocketShutdown.Send);
        }
        public async ValueTask DisposeAsync()
        {
            Events.Dispose(); Auth.Dispose(); _stop.Cancel();
            await _app.StopAsync(); await _app.DisposeAsync(); _http.Dispose(); _stop.Dispose();
        }
    }
}
