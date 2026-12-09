using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.DirectConnections;
using SiloPlayer.Core.Services.DirectConnections;
using static SiloPlayer.Tests.DirectConnectionSamples;

namespace SiloPlayer.Tests;

public sealed class DirectConnectionServiceTests
{
    private sealed class Harness : IAsyncDisposable
    {
        public DirectConnectionTestClock Clock { get; } = new();
        public FakeDirectConnectionsApi Api { get; }
        public FakeDirectEngineHost Engine { get; } = new();
        public DirectConnectionMemoryCredentials Credentials { get; } = new();
        public DirectConnectionCaptureLog Log { get; } = new();
        public FakeDirectConnectionInstanceLock Lock { get; } = new();
        public DirectConnectionService Service { get; }
        public DirectConnectionSession Session { get; }
        public int Changes;

        public Harness(string serverUrl = ServerUrl, string? connectionPath = null)
        {
            Api = new(Clock);
            Session = new(serverUrl, "account-1", 1);
            Service = new(Api, Engine, new DirectConnectionNodeKeyStore(Credentials), connectionPath, Clock, Log, Lock);
            Service.Changed += () => Interlocked.Increment(ref Changes);
        }

        public Task SettleAsync() => Service.SettleAsync();

        public async Task SignInAsync()
        {
            Service.SetAccount(Session);
            await SettleAsync();
        }

        public async Task EnrolledAsync()
        {
            await SignInAsync();
            Engine.RaiseStarted();
            await SettleAsync();
            Assert.True(Service.CanRequestDirect);
        }

        public async Task AdvanceAsync(TimeSpan by)
        {
            Clock.Advance(by);
            await SettleAsync();
        }

        public string? SavedKeyHex => SavedKey(ServerId, Session.AccountId);

        public string? SavedKey(string serverId, string accountId)
            => Credentials.LoadCredential(DirectConnectionNodeKeyStore.ServerScope(serverId), DirectConnectionNodeKeyStore.KeyName(accountId));

        public ValueTask DisposeAsync() => Service.DisposeAsync();
    }

    [Fact]
    public async Task DirectConnectionServiceFollowsTheContractOrder()
    {
        await using var h = new Harness();
        await h.SignInAsync();

        // Capability and server identity first, then the instance lock, then the helper with the node key and no ticket;
        // nothing enrolls before started.
        Assert.Equal(new string?[] { null }, h.Api.CapabilityETags);
        Assert.Equal(1, h.Api.IdentityReads);
        Assert.Equal(new[] { (ServerId, "account-1") }, h.Lock.Held);
        var start = Assert.Single(h.Engine.Starts);
        Assert.Null(start.Ticket);
        Assert.Equal("silo.example", start.Parameters.Authority);
        Assert.Equal("https://silo.example/base/api/v2/direct-connections", start.Parameters.CoordinationUrl.AbsoluteUri);
        Assert.Equal(h.SavedKeyHex, start.Parameters.NodePrivateKeyHex);
        Assert.Matches("^[0-9a-f]{64}$", start.Parameters.NodePrivateKeyHex);
        Assert.Equal(new DirectEngineHostKey(ApiNodeKey, TlsPin), start.Parameters.Host);
        Assert.Equal(new[] { "stun.example:3478" }, start.Parameters.StunServers);
        Assert.Equal(new DirectEnginePolicy(true, 16), start.Parameters.Policy);
        Assert.Empty(h.Api.Enrolls);
        Assert.Equal(DirectConnectionState.Starting, h.Service.Status.State);
        Assert.False(h.Service.CanRequestDirect);

        // The public key comes from started; the ticket goes back to the helper.
        h.Engine.RaiseStarted();
        await h.SettleAsync();
        var enroll = Assert.Single(h.Api.Enrolls);
        Assert.Equal(DeviceNodeKey, enroll.Key);
        Assert.Equal("automatic", enroll.Path);
        Assert.Equal((start.Instance, Ticket(1)), Assert.Single(h.Engine.Tickets));
        Assert.True(h.Service.CanRequestDirect);
        Assert.Equal(DirectConnectionState.Enrolled, h.Service.Status.State);
        Assert.True(h.Service.TryGetGateway(out var gateway));
        Assert.Equal(PipeName, gateway.PipeName);
        Assert.Equal(HelperProcessId, gateway.ProcessId);
        Assert.Equal(1, gateway.Generation);
        Assert.Equal(1, h.Service.Status.GatewayGeneration);
        Assert.Equal(GatewayToken, gateway.Token);
        Assert.Equal(ServerUrl, gateway.SavedBaseUrl);
        Assert.True(h.Service.CanStartDirectSession);
        Assert.DoesNotContain(GatewayToken, gateway.ToString());
        Assert.True(h.Changes > 0);
    }

    [Fact]
    public async Task DirectConnectionRenewalRunsAtHalfTheRemainingLeaseAndSendsEachTicket()
    {
        await using var h = new Harness();
        await h.EnrolledAsync();
        await h.AdvanceAsync(TimeSpan.FromMinutes(5) - TimeSpan.FromSeconds(1));
        Assert.Single(h.Api.Enrolls);
        await h.AdvanceAsync(TimeSpan.FromSeconds(1));
        Assert.Equal(2, h.Api.Enrolls.Count);
        Assert.Equal(Ticket(2), h.Engine.Tickets[^1].Ticket);
        Assert.True(h.Service.CanRequestDirect);

        // The next lease is 4 minutes: renew after 2.
        // (It answers the renewal five minutes from now, so it expires nine minutes from now.)
        h.Api.EnrollResults.Enqueue(new(DirectConnectionEnrollOutcome.Enrolled,
            new DirectConnectionEnrollment(Ticket(3), h.Clock.GetUtcNow() + TimeSpan.FromMinutes(9), "/api/v2/direct-connections")));
        await h.AdvanceAsync(TimeSpan.FromMinutes(5));
        Assert.Equal(3, h.Api.Enrolls.Count);
        await h.AdvanceAsync(TimeSpan.FromMinutes(2) - TimeSpan.FromSeconds(1));
        Assert.Equal(3, h.Api.Enrolls.Count);
        await h.AdvanceAsync(TimeSpan.FromSeconds(1));
        Assert.Equal(4, h.Api.Enrolls.Count);
        Assert.Equal(4, h.Engine.Tickets.Count);
    }

    [Fact]
    public async Task DirectConnectionTicketThatExpiresWithoutRenewalStopsDirect()
    {
        await using var h = new Harness();
        await h.EnrolledAsync();
        for (var i = 0; i < 20; i++) h.Api.EnrollResults.Enqueue(new(DirectConnectionEnrollOutcome.Failed, Status: 500));
        await h.AdvanceAsync(TimeSpan.FromMinutes(5));
        Assert.Equal(2, h.Api.Enrolls.Count);
        Assert.True(h.Service.CanRequestDirect); // The first ticket is still good.
        await h.AdvanceAsync(TimeSpan.FromMinutes(5));
        Assert.False(h.Service.CanRequestDirect);
        Assert.False(h.Service.TryGetGateway(out _));
    }

    [Theory]
    [InlineData("disabled", true, "available", "1", "disabled")]
    [InlineData("not_configured", false, "available", "", "not_configured")]
    [InlineData("future_state", true, "available", "1", "unavailable")]
    [InlineData("available", false, "available", "1", "not_allowed")]
    [InlineData("available", true, "unavailable", "1", "host_unavailable")]
    [InlineData("available", true, "draining", "1", "host_draining")]
    [InlineData("available", true, "available", "", "protocol_revision")]
    public async Task DirectConnectionUnusableCapabilityNeverStartsTheHelper(string state, bool allowed, string hostState, string protocol, string reason)
    {
        await using var h = new Harness();
        h.Api.Capability = () => new(DirectConnectionsCapabilityOutcome.Document, Capability(state, allowed, hostState, protocol), null);
        await h.SignInAsync();
        Assert.Empty(h.Engine.Starts);
        Assert.Empty(h.Api.Enrolls);
        Assert.Equal(DirectConnectionState.Off, h.Service.Status.State);
        Assert.Equal(reason, h.Service.Status.Reason);
    }

    [Theory]
    [InlineData("http://silo.example/base")]
    [InlineData("https://user:pass@silo.example")]
    public async Task DirectConnectionPlainHttpOrCredentialedServerNeverEnrolls(string serverUrl)
    {
        await using var h = new Harness(serverUrl);
        await h.SignInAsync();
        Assert.Empty(h.Engine.Starts);
        Assert.Empty(h.Api.Enrolls);
        Assert.Equal("insecure_server", h.Service.Status.Reason);
        Assert.Null(h.SavedKeyHex);
    }

    [Theory]
    [InlineData(DirectConnectionsCapabilityOutcome.Unsupported, "unsupported")]
    [InlineData(DirectConnectionsCapabilityOutcome.Invalid, "invalid_document")]
    public async Task DirectConnectionServerWithoutTheFeatureStaysOnTheRegularPath(DirectConnectionsCapabilityOutcome outcome, string reason)
    {
        await using var h = new Harness();
        h.Api.Capability = () => new(outcome, Status: 404);
        await h.SignInAsync();
        Assert.Empty(h.Engine.Starts);
        Assert.Null(h.SavedKeyHex);
        Assert.Equal(reason, h.Service.Status.Reason);
    }

    [Fact]
    public async Task DirectConnectionRevisionTheHelperDoesNotListStopsIt()
    {
        await using var h = new Harness();
        h.Api.Capability = () => new(DirectConnectionsCapabilityOutcome.Document, Capability(protocol: "2"), null);
        await h.SignInAsync();
        Assert.Single(h.Engine.Starts);
        h.Engine.RaiseStarted(revision: "1");
        await h.SettleAsync();
        Assert.Equal(1, h.Engine.Stops);
        Assert.Empty(h.Api.Enrolls);
        Assert.Equal("protocol_revision", h.Service.Status.Reason);

        // Known now: the next refetch does not start the helper again.
        h.Service.Refetch();
        await h.SettleAsync();
        Assert.Single(h.Engine.Starts);
        // "1" versus "1.0" is not equal: exact comparison only.
        h.Api.Capability = () => new(DirectConnectionsCapabilityOutcome.Document, Capability(protocol: "1.0"), null);
        h.Service.Refetch();
        await h.SettleAsync();
        Assert.Single(h.Engine.Starts);
    }

    [Fact]
    public async Task DirectConnectionConditionalRefetchKeepsTheDocumentOnNotModified()
    {
        await using var h = new Harness();
        await h.EnrolledAsync();
        h.Api.Capability = () => new(DirectConnectionsCapabilityOutcome.NotModified, ETag: "\"etag-1\"");
        h.Service.Refetch();
        await h.SettleAsync();
        Assert.Equal(new string?[] { null, "\"etag-1\"" }, h.Api.CapabilityETags);
        Assert.Single(h.Engine.Starts);
        Assert.Empty(h.Engine.Updates);
        Assert.True(h.Service.CanRequestDirect);
    }

    [Fact]
    public async Task DirectConnectionCapabilityChangesWhileEnrolledSendOnlyChangedMembers()
    {
        await using var h = new Harness();
        await h.EnrolledAsync();
        var instance = h.Engine.Current;

        h.Api.Capability = () => new(DirectConnectionsCapabilityOutcome.Document, Capability(stun: ["stun2.example:3478"]), "\"e2\"");
        h.Service.Refetch();
        await h.SettleAsync();
        var update = Assert.Single(h.Engine.Updates);
        Assert.Equal(instance, update.Instance);
        Assert.Null(update.Update.Host);
        Assert.Null(update.Update.Policy);
        Assert.Equal(new[] { "stun2.example:3478" }, update.Update.StunServers);

        h.Api.Capability = () => new(DirectConnectionsCapabilityOutcome.Document, Capability(stun: ["stun2.example:3478"], nodeKey: OtherApiNodeKey, ack: false), "\"e3\"");
        h.Service.Refetch();
        await h.SettleAsync();
        Assert.Equal(2, h.Engine.Updates.Count);
        Assert.Equal(new DirectEngineHostKey(OtherApiNodeKey, TlsPin), h.Engine.Updates[1].Update.Host);
        Assert.Equal(new DirectEnginePolicy(false, 16), h.Engine.Updates[1].Update.Policy);
        Assert.Null(h.Engine.Updates[1].Update.StunServers);

        // The same values again: nothing is sent.
        h.Service.Refetch();
        await h.SettleAsync();
        Assert.Equal(2, h.Engine.Updates.Count);
        Assert.Single(h.Engine.Starts);
        Assert.True(h.Service.CanRequestDirect);

        // A new coordination base restarts the helper with the same key and the ticket it holds.
        h.Api.Capability = () => new(DirectConnectionsCapabilityOutcome.Document, Capability(coordination: "https://coord.example/dc", nodeKey: OtherApiNodeKey, ack: false,
            stun: ["stun2.example:3478"]), "\"e4\"");
        h.Service.Refetch();
        await h.SettleAsync();
        Assert.Equal(2, h.Engine.Starts.Count);
        Assert.Equal("https://coord.example/dc", h.Engine.Starts[1].Parameters.CoordinationUrl.AbsoluteUri);
        Assert.Equal(h.Engine.Starts[0].Parameters.NodePrivateKeyHex, h.Engine.Starts[1].Parameters.NodePrivateKeyHex);
        Assert.Equal(Ticket(1), h.Engine.Starts[1].Ticket);

        // Turned off on the server: the helper stops and the regular path is used.
        h.Api.Capability = () => new(DirectConnectionsCapabilityOutcome.Document, Capability("disabled"), "\"e5\"");
        h.Service.Refetch();
        await h.SettleAsync();
        Assert.Equal(DirectConnectionState.Off, h.Service.Status.State);
        Assert.False(h.Service.CanRequestDirect);
        Assert.Equal(0, h.Engine.Current);

        // Back on: looked at again on the next refetch.
        h.Api.Capability = () => new(DirectConnectionsCapabilityOutcome.Document, Capability(), "\"e6\"");
        h.Service.Refetch();
        await h.SettleAsync();
        Assert.Equal(3, h.Engine.Starts.Count);
    }

    [Fact]
    public async Task DirectConnectionRejectedCoordinationEnrollsAgainAndSendsTheNewTicket()
    {
        await using var h = new Harness();
        await h.EnrolledAsync();
        var pending = h.Api.PendingEnroll = new();
        h.Engine.Raise(new DirectEngineCoordination("rejected", 401, null));
        await h.SettleAsync();
        Assert.Equal(2, h.Api.Enrolls.Count);
        Assert.False(h.Service.CanRequestDirect);
        var ticketsSent = h.Engine.Tickets.Count;
        pending.SetResult(h.Api.NextEnrolled());
        // The answer reaches the service from another thread; settling only covers what has already been posted to it.
        await DirectConnectionWait.UntilAsync(() => h.Engine.Tickets.Count > ticketsSent, "the ticket of the second enrollment");
        await h.SettleAsync();
        Assert.Equal(Ticket(2), h.Engine.Tickets[^1].Ticket);
        Assert.True(h.Service.CanRequestDirect);
        h.Engine.Raise(new DirectEngineCoordination("ok", 200, null));
        await h.SettleAsync();

        // After an accepted ticket the next rejection enrolls at once; another one before coordination
        // succeeds waits instead of looping.
        h.Engine.Raise(new DirectEngineCoordination("rejected", 403, null));
        await h.SettleAsync();
        Assert.Equal(3, h.Api.Enrolls.Count);
        h.Engine.Raise(new DirectEngineCoordination("rejected", 403, null));
        await h.SettleAsync();
        Assert.Equal(3, h.Api.Enrolls.Count);
        await h.AdvanceAsync(TimeSpan.FromSeconds(4) - TimeSpan.FromMilliseconds(1));
        Assert.Equal(3, h.Api.Enrolls.Count);
        await h.AdvanceAsync(TimeSpan.FromMilliseconds(1));
        Assert.Equal(4, h.Api.Enrolls.Count);
        Assert.True(h.Service.CanRequestDirect);
    }

    [Fact]
    public async Task DirectConnectionNodeKeyConflictMakesANewKeyRestartsTheHelperAndIsBounded()
    {
        await using var h = new Harness();
        for (var i = 0; i < 10; i++) h.Api.EnrollResults.Enqueue(new(DirectConnectionEnrollOutcome.NodeKeyConflict, Status: 409, Code: "direct_node_key_conflict"));
        await h.SignInAsync();
        var keys = new List<string> { h.SavedKeyHex! };
        h.Engine.RaiseStarted(DeviceNodeKey);
        await h.SettleAsync();
        for (var round = 1; round <= DirectConnectionService.MaxNodeKeyConflicts; round++)
        {
            Assert.Equal(round + 1, h.Engine.Starts.Count);
            var restarted = h.Engine.Starts[^1];
            Assert.Null(restarted.Ticket);
            Assert.Equal(h.SavedKeyHex, restarted.Parameters.NodePrivateKeyHex);
            Assert.DoesNotContain(h.SavedKeyHex!, keys);
            keys.Add(h.SavedKeyHex!);
            h.Engine.RaiseStarted("nodekey:" + new string((char)('a' + round), 64));
            await h.SettleAsync();
            Assert.Equal("nodekey:" + new string((char)('a' + round), 64), h.Api.Enrolls[^1].Key);
        }
        Assert.Equal(DirectConnectionService.MaxNodeKeyConflicts + 1, h.Api.Enrolls.Count);
        Assert.Equal(DirectConnectionState.Failed, h.Service.Status.State);
        Assert.Equal("node_key_conflict", h.Service.Status.Reason);
        Assert.Equal(0, h.Engine.Current);
        Assert.Equal(DirectConnectionService.MaxNodeKeyConflicts + 1, h.Engine.Starts.Count);
    }

    [Fact]
    public async Task DirectConnectionDeviceLimitStopsAndIsShownUntilTheNextRefetch()
    {
        await using var h = new Harness();
        h.Api.EnrollResults.Enqueue(new(DirectConnectionEnrollOutcome.DeviceLimit, Status: 409, Code: "direct_device_limit"));
        await h.SignInAsync();
        h.Engine.RaiseStarted();
        await h.SettleAsync();
        Assert.Equal(DirectConnectionState.DeviceLimit, h.Service.Status.State);
        Assert.False(h.Service.CanRequestDirect);
        Assert.Equal(0, h.Engine.Current);
        await h.AdvanceAsync(TimeSpan.FromHours(1));
        Assert.Single(h.Api.Enrolls);
        h.Service.Refetch();
        await h.SettleAsync();
        Assert.Equal(2, h.Engine.Starts.Count);
    }

    [Theory]
    [InlineData(DirectConnectionEnrollOutcome.CapabilityDisabled, DirectConnectionState.Off, "capability_disabled")]
    [InlineData(DirectConnectionEnrollOutcome.PermissionDenied, DirectConnectionState.Off, "permission_denied")]
    [InlineData(DirectConnectionEnrollOutcome.NotFound, DirectConnectionState.Off, "not_found")]
    [InlineData(DirectConnectionEnrollOutcome.SessionExpired, DirectConnectionState.SessionExpired, "session_expired")]
    public async Task DirectConnectionTerminalEnrollmentProblemsStopTheHelper(DirectConnectionEnrollOutcome outcome, DirectConnectionState state, string reason)
    {
        await using var h = new Harness();
        h.Api.EnrollResults.Enqueue(new(outcome));
        await h.SignInAsync();
        h.Engine.RaiseStarted();
        await h.SettleAsync();
        Assert.Equal(state, h.Service.Status.State);
        Assert.Equal(reason, h.Service.Status.Reason);
        Assert.Equal(1, h.Engine.Stops);
        Assert.False(h.Service.CanRequestDirect);
        await h.AdvanceAsync(TimeSpan.FromHours(1));
        Assert.Single(h.Api.Enrolls);
        Assert.Single(h.Engine.Starts);
    }

    [Fact]
    public async Task DirectConnectionDependencyUnavailableWaitsRetryAfter()
    {
        await using var h = new Harness();
        h.Api.EnrollResults.Enqueue(new(DirectConnectionEnrollOutcome.DependencyUnavailable, RetryAfter: TimeSpan.FromSeconds(7), Status: 503));
        await h.SignInAsync();
        h.Engine.RaiseStarted();
        await h.SettleAsync();
        Assert.Equal(DirectConnectionState.Waiting, h.Service.Status.State);
        await h.AdvanceAsync(TimeSpan.FromSeconds(7) - TimeSpan.FromMilliseconds(1));
        Assert.Single(h.Api.Enrolls);
        await h.AdvanceAsync(TimeSpan.FromMilliseconds(1));
        Assert.Equal(2, h.Api.Enrolls.Count);
        Assert.True(h.Service.CanRequestDirect);
    }

    [Fact]
    public async Task DirectConnectionCapabilityDependencyUnavailableRefetchesAfterRetryAfter()
    {
        await using var h = new Harness();
        var reads = 0;
        h.Api.Capability = () => ++reads == 1
            ? new(DirectConnectionsCapabilityOutcome.DependencyUnavailable, RetryAfter: TimeSpan.FromSeconds(5), Status: 503)
            : new(DirectConnectionsCapabilityOutcome.Document, Capability(), null);
        await h.SignInAsync();
        Assert.Empty(h.Engine.Starts);
        await h.AdvanceAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(2, reads);
        Assert.Single(h.Engine.Starts);
    }

    [Fact]
    public async Task DirectConnectionTransportFailuresBackOff()
    {
        await using var h = new Harness();
        for (var i = 0; i < 5; i++) h.Api.EnrollResults.Enqueue(new(DirectConnectionEnrollOutcome.Failed));
        await h.SignInAsync();
        h.Engine.RaiseStarted();
        await h.SettleAsync();
        foreach (var seconds in new[] { 5, 10, 20, 40, 80 })
        {
            var before = h.Api.Enrolls.Count;
            await h.AdvanceAsync(TimeSpan.FromSeconds(seconds) - TimeSpan.FromMilliseconds(1));
            Assert.Equal(before, h.Api.Enrolls.Count);
            await h.AdvanceAsync(TimeSpan.FromMilliseconds(1));
            Assert.Equal(before + 1, h.Api.Enrolls.Count);
        }
        Assert.True(h.Service.CanRequestDirect);
    }

    [Fact]
    public async Task DirectConnectionSignOutDuringEnrollmentInFlightWithdrawsAndDropsTheLateTicket()
    {
        await using var h = new Harness();
        await h.SignInAsync();
        var key = h.SavedKeyHex;
        Assert.NotNull(key);
        h.Api.PendingEnroll = new();
        var pending = h.Api.PendingEnroll;
        h.Engine.RaiseStarted();
        await h.SettleAsync();
        var inFlight = Assert.Single(h.Api.Enrolls);

        var signOut = h.Service.SignOutAsync();
        await h.SettleAsync();
        await signOut;
        Assert.True(inFlight.Ct.IsCancellationRequested);
        Assert.Single(h.Api.Withdrawals);
        Assert.Equal(1, h.Engine.Stops);
        Assert.Null(h.SavedKeyHex);

        pending.SetResult(h.Api.NextEnrolled());
        await h.SettleAsync();
        Assert.Empty(h.Engine.Tickets);
        Assert.False(h.Service.CanRequestDirect);
        Assert.Equal("signed_out", h.Service.Status.Reason);
        await h.AdvanceAsync(TimeSpan.FromHours(1));
        Assert.Single(h.Api.Enrolls);
        Assert.Single(h.Engine.Starts);
    }

    [Fact]
    public async Task DirectConnectionSignOutAfterTheSessionEndedSkipsTheWithdrawal()
    {
        await using var h = new Harness();
        await h.EnrolledAsync();
        h.Api.SessionCurrent = false;
        await h.Service.SignOutAsync();
        Assert.Empty(h.Api.Withdrawals);
        Assert.Null(h.SavedKeyHex);
        Assert.Equal(0, h.Engine.Current);
        Assert.False(h.Service.CanRequestDirect);
    }

    [Fact]
    public async Task DirectConnectionWithdrawalIsBounded()
    {
        await using var h = new Harness();
        await h.EnrolledAsync();
        h.Api.PendingWithdraw = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var signOut = h.Service.SignOutAsync();
        await h.SettleAsync();
        Assert.False(signOut.IsCompleted);
        h.Clock.Advance(DirectConnectionService.WithdrawBound);
        await signOut.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(h.Api.Withdrawals[0].Ct.IsCancellationRequested);
    }

    [Fact]
    public async Task DirectConnectionAccountOrServerChangeDeletesTheOldKeyAndStartsAgain()
    {
        await using var h = new Harness();
        await h.EnrolledAsync();
        var oldKey = h.SavedKeyHex;
        var other = new DirectConnectionSession(ServerUrl, "account-2", 2);
        h.Service.SetAccount(other);
        await h.SettleAsync();
        Assert.Null(h.SavedKeyHex);
        Assert.Single(h.Api.Withdrawals);
        Assert.Equal(2, h.Engine.Starts.Count);
        Assert.NotEqual(oldKey, h.Engine.Starts[1].Parameters.NodePrivateKeyHex);
        Assert.Equal(h.SavedKey(ServerId, "account-2"), h.Engine.Starts[1].Parameters.NodePrivateKeyHex);
        Assert.False(h.Service.CanRequestDirect);

        // Another server for the same account: that server's key, never this one.
        h.Api.Identity = () => new(DirectConnectionServerIdentityOutcome.Identity, OtherServerId);
        var otherServer = new DirectConnectionSession("https://other.example", "account-2", 3);
        h.Service.SetAccount(otherServer);
        await h.SettleAsync();
        Assert.Null(h.SavedKey(ServerId, "account-2"));
        Assert.Equal(h.SavedKey(OtherServerId, "account-2"), h.Engine.Starts[2].Parameters.NodePrivateKeyHex);
        Assert.Equal(new[] { (OtherServerId, "account-2") }, h.Lock.Held);
        Assert.Equal("https://other.example/api/v2/direct-connections", h.Engine.Starts[2].Parameters.CoordinationUrl.AbsoluteUri);
    }

    [Fact]
    public async Task DirectConnectionNewLoginOfTheSameAccountKeepsTheKeyAndEnrollsAgain()
    {
        await using var h = new Harness();
        await h.EnrolledAsync();
        var key = h.SavedKeyHex;
        h.Service.SetAccount(h.Session with { AuthenticationGeneration = 2 });
        await h.SettleAsync();
        Assert.Equal(key, h.SavedKeyHex);
        Assert.Empty(h.Api.Withdrawals);
        Assert.Equal(2, h.Engine.Starts.Count);
        Assert.Equal(key, h.Engine.Starts[1].Parameters.NodePrivateKeyHex);
        h.Engine.RaiseStarted();
        await h.SettleAsync();
        Assert.Equal(2, h.Api.Enrolls.Count);
        Assert.Equal(2, h.Api.Enrolls[1].Session.AuthenticationGeneration);
    }

    [Fact]
    public async Task DirectConnectionReplacementEnrollmentWaitsForTheEndingSessionsWithdrawal()
    {
        await using var h = new Harness();
        await h.EnrolledAsync();
        var pending = new TaskCompletionSource<DirectConnectionWithdrawOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Api.PendingWithdraw = pending;
        var oldKey = h.SavedKeyHex;
        var withdrawal = h.Service.EndSessionAsync(h.Session, ct => h.Api.WithdrawAsync(h.Session, ct), replacing: true);
        h.Service.SetAccount(h.Session with { AuthenticationGeneration = 2 });
        await h.SettleAsync();
        Assert.Equal(oldKey, h.SavedKeyHex);
        Assert.Single(h.Api.Withdrawals);

        h.Engine.RaiseStarted();
        await h.SettleAsync();
        Assert.Single(h.Api.Enrolls);
        pending.SetResult(DirectConnectionWithdrawOutcome.Withdrawn);
        await withdrawal.WaitAsync(TimeSpan.FromSeconds(10));
        await DirectConnectionWait.UntilAsync(() => h.Service.CanRequestDirect, "replacement enrollment");
        Assert.Equal(2, h.Api.Enrolls.Count);
        Assert.Equal(2, h.Api.Enrolls[1].Session.AuthenticationGeneration);
    }

    [Fact]
    public async Task DirectConnectionPathSettingChangeEnrollsAgainWithTheNewValue()
    {
        await using var h = new Harness(connectionPath: "direct_only");
        Assert.Equal("direct_only", h.Service.ConnectionPath);
        await h.EnrolledAsync();
        Assert.Equal("direct_only", h.Api.Enrolls[0].Path);
        h.Service.SetConnectionPath("automatic");
        await h.SettleAsync();
        Assert.Equal("automatic", h.Api.Enrolls[1].Path);
        Assert.Equal("automatic", h.Service.ConnectionPath);

        // A change while an enrollment runs enrolls again once it returns.
        h.Api.PendingEnroll = new();
        var pending = h.Api.PendingEnroll;
        h.Service.SetConnectionPath("direct_only");
        await h.SettleAsync();
        h.Service.SetConnectionPath("automatic");
        await h.SettleAsync();
        Assert.Equal(3, h.Api.Enrolls.Count);
        pending.SetResult(h.Api.NextEnrolled());
        await DirectConnectionWait.UntilAsync(() => h.Api.Enrolls.Count >= 4, "the enrollment after the path change");
        await h.SettleAsync();
        Assert.Equal(4, h.Api.Enrolls.Count);
        Assert.Equal("automatic", h.Api.Enrolls[3].Path);
        // Unknown values are automatic.
        h.Service.SetConnectionPath("sideways");
        await h.SettleAsync();
        Assert.Equal("automatic", h.Service.ConnectionPath);
    }

    [Fact]
    public async Task DirectConnectionUnexpectedHelperExitPausesDirectUntilStartedAgain()
    {
        await using var h = new Harness();
        await h.EnrolledAsync();
        h.Engine.Raise(new DirectEnginePath("direct", PortMapped: true));
        await h.SettleAsync();
        Assert.Equal(DirectConnectionPathClass.DirectMapped, h.Service.PathClass);
        h.Engine.Raise(new DirectEngineExited(2, Unexpected: true));
        await h.SettleAsync();
        Assert.False(h.Service.CanRequestDirect);
        Assert.Equal(DirectConnectionPathClass.None, h.Service.PathClass);
        Assert.False(h.Service.TryGetGateway(out _));

        const string newToken = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
        const string newPipe = "SiloPlayer.DirectEngine.ffeeddccbbaa99887766554433221100";
        h.Engine.RaiseStarted(token: newToken, pipe: newPipe, processId: 5150);
        await h.SettleAsync();
        Assert.Single(h.Api.Enrolls); // Same key, ticket still good: no new enrollment.
        Assert.Equal(2, h.Engine.Tickets.Count);
        Assert.True(h.Service.TryGetGateway(out var gateway));
        Assert.Equal(newPipe, gateway.PipeName);
        Assert.Equal(5150, gateway.ProcessId);
        Assert.Equal(2, gateway.Generation);
        Assert.Equal(newToken, gateway.Token);
        h.Engine.Raise(new DirectEnginePath("direct", PortMapped: false));
        await h.SettleAsync();
        Assert.Equal(DirectConnectionPathClass.Direct, h.Service.PathClass);
    }

    [Fact]
    public async Task DirectConnectionRefusedHelperIsNotRetriedUntilTheNextRefetch()
    {
        await using var h = new Harness();
        await h.SignInAsync();
        h.Engine.Raise(new DirectEngineLaunchRefused("hash_mismatch"));
        await h.SettleAsync();
        Assert.Equal(DirectConnectionState.Failed, h.Service.Status.State);
        Assert.Equal("engine_hash_mismatch", h.Service.Status.Reason);
        Assert.Equal(1, h.Engine.Stops);
        await h.AdvanceAsync(TimeSpan.FromHours(1));
        Assert.Single(h.Engine.Starts);
    }

    [Fact]
    public async Task DirectConnectionEventsFromAnEarlierHelperAreIgnored()
    {
        await using var h = new Harness();
        await h.SignInAsync();
        var first = h.Engine.Current;
        h.Api.Capability = () => new(DirectConnectionsCapabilityOutcome.Document, Capability(coordination: "https://coord.example/dc"), null);
        h.Service.Refetch();
        await h.SettleAsync();
        Assert.NotEqual(first, h.Engine.Current);
        h.Engine.Raise(new DirectEngineStarted(1, DeviceNodeKey, 1, null, ["1"]), new DirectEngineGatewayAccess(PipeName, GatewayToken, HelperProcessId), first);
        await h.SettleAsync();
        Assert.Empty(h.Api.Enrolls);
    }

    [Fact]
    public async Task DirectConnectionSessionExpiredCapabilityStopsWithoutRetrying()
    {
        await using var h = new Harness();
        await h.EnrolledAsync();
        h.Api.Capability = () => new(DirectConnectionsCapabilityOutcome.SessionExpired, Status: 401);
        h.Service.Refetch();
        await h.SettleAsync();
        Assert.Equal(DirectConnectionState.SessionExpired, h.Service.Status.State);
        Assert.Equal(0, h.Engine.Current);
        await h.AdvanceAsync(TimeSpan.FromHours(1));
        Assert.Equal(2, h.Api.CapabilityETags.Count);
    }

    [Fact]
    public async Task DirectConnectionNoSecretReachesTheLog()
    {
        var h = new Harness();
        h.Api.EnrollResults.Enqueue(new(DirectConnectionEnrollOutcome.NodeKeyConflict, Status: 409, Code: "direct_node_key_conflict"));
        await h.SignInAsync();
        var keys = new List<string> { h.SavedKeyHex! };
        h.Engine.RaiseStarted();
        await h.SettleAsync();
        keys.Add(h.SavedKeyHex!);
        h.Engine.RaiseStarted(SecondDeviceNodeKey);
        await h.SettleAsync();
        h.Engine.Raise(new DirectEngineCoordination("rejected", 401, null));
        await h.SettleAsync();
        await h.AdvanceAsync(TimeSpan.FromMinutes(5));
        h.Service.SetConnectionPath("direct_only");
        await h.SettleAsync();
        await h.Service.SignOutAsync();
        await h.Service.DisposeAsync();

        var tickets = Enumerable.Range(1, h.Api.Enrolls.Count + 1).Select(Ticket).ToList();
        Assert.True(h.Engine.Tickets.Count >= 3);
        Assert.NotEmpty(h.Log.Lines);
        foreach (var secret in tickets.Concat(keys).Append(GatewayToken))
            Assert.DoesNotContain(secret, h.Log.All, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("dct", h.Log.All);
    }

    [Fact]
    public async Task DirectConnectionDisposeCancelsTimersAndStopsTheHelper()
    {
        var h = new Harness();
        await h.EnrolledAsync();
        await h.Service.DisposeAsync();
        Assert.Equal(1, h.Engine.Stops);
        Assert.False(h.Service.CanRequestDirect);
        Assert.Empty(h.Clock.Pending);
        h.Clock.Advance(TimeSpan.FromHours(1));
        Assert.Single(h.Api.Enrolls);
        await h.Service.SignOutAsync(); // Completes after dispose.
    }
}
