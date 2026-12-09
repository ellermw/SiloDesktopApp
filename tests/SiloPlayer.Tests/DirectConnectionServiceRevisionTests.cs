using SiloPlayer.Core.Api;
using SiloPlayer.Core.Services.DirectConnections;
using static SiloPlayer.Tests.DirectConnectionSamples;

namespace SiloPlayer.Tests;

/// <summary>The service rules added by the design review: identity scope, one enrolling instance, draining, mismatches,
/// liveness give-up and the "direct path became unavailable" signal.</summary>
public sealed class DirectConnectionServiceRevisionTests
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
        public DirectConnectionSession Session { get; } = new(ServerUrl, "account-1", 1);
        public List<DirectPathUnavailable> Unavailable { get; } = [];

        public Harness()
        {
            Api = new(Clock);
            Service = new(Api, Engine, new DirectConnectionNodeKeyStore(Credentials), null, Clock, Log, Lock);
            Service.PathUnavailable += item => { lock (Unavailable) Unavailable.Add(item); };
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

        public async Task RaiseAsync(DirectEngineEvent @event)
        {
            Engine.Raise(@event);
            await SettleAsync();
        }

        public async Task AdvanceAsync(TimeSpan by)
        {
            Clock.Advance(by);
            await SettleAsync();
        }

        public string? SavedKey(string serverId, string accountId)
            => Credentials.LoadCredential(DirectConnectionNodeKeyStore.ServerScope(serverId), DirectConnectionNodeKeyStore.KeyName(accountId));

        public ValueTask DisposeAsync() => Service.DisposeAsync();
    }

    // ---- Item 5: node key per server identity and account ----

    [Fact]
    public async Task DirectConnectionServerWhoseIdentityCannotBeReadDoesNotEnroll()
    {
        await using var h = new Harness();
        var reads = 0;
        h.Api.Identity = () => ++reads == 1 ? new(DirectConnectionServerIdentityOutcome.Failed, Status: 500)
            : new(DirectConnectionServerIdentityOutcome.Identity, ServerId);
        await h.SignInAsync();
        Assert.Empty(h.Engine.Starts);
        Assert.Empty(h.Lock.Held);
        Assert.Empty(h.Credentials.Values);
        Assert.Equal(DirectConnectionState.Off, h.Service.Status.State);
        Assert.Equal("server_identity", h.Service.Status.Reason);

        // Read again with backoff; once the identity is known the helper starts.
        await h.AdvanceAsync(DirectConnectionService.FailureRetryStart);
        Assert.Equal(2, reads);
        Assert.Single(h.Engine.Starts);
        Assert.Equal(h.SavedKey(ServerId, "account-1"), h.Engine.Starts[0].Parameters.NodePrivateKeyHex);
    }

    [Fact]
    public async Task DirectConnectionIdentityIsReadOnlyForAnAvailableDocument()
    {
        await using var h = new Harness();
        h.Api.Capability = () => new(DirectConnectionsCapabilityOutcome.Unsupported, Status: 404);
        await h.SignInAsync();
        h.Api.Capability = () => new(DirectConnectionsCapabilityOutcome.Document, Capability("disabled"), null);
        h.Service.Refetch();
        await h.SettleAsync();
        Assert.Equal(0, h.Api.IdentityReads);
        Assert.Empty(h.Engine.Starts);
    }

    [Fact]
    public async Task DirectConnectionTwoAddressesOfOneServerShareTheKey()
    {
        await using var h = new Harness();
        // The key another saved address of the same server_id made.
        const string shared = "0f0e0d0c0b0a09080706050403020100f0e0d0c0b0a090807060504030201000";
        h.Credentials.SaveCredential(DirectConnectionNodeKeyStore.ServerScope(ServerId), DirectConnectionNodeKeyStore.KeyName("account-1"), shared);
        h.Service.SetAccount(new("https://silo-lan.example", "account-1", 1));
        await h.SettleAsync();
        Assert.Equal(shared, Assert.Single(h.Engine.Starts).Parameters.NodePrivateKeyHex);
        Assert.Equal(ServerId, h.Credentials.LoadCredential("https://silo-lan.example", DirectConnectionNodeKeyStore.ServerIdentityKey));
        // Nothing is keyed by the address itself.
        Assert.DoesNotContain(h.Credentials.Values, entry => entry.Key.Server == "https://silo-lan.example" &&
            entry.Key.Key.StartsWith(DirectConnectionNodeKeyStore.KeyNamePrefix, StringComparison.Ordinal));
    }

    [Fact]
    public async Task DirectConnectionDocumentFromAnotherServerIdentityIsNotAppliedToTheRunningHelper()
    {
        await using var h = new Harness();
        await h.EnrolledAsync();
        var first = h.Engine.Current;
        var firstKey = h.Engine.Starts[0].Parameters.NodePrivateKeyHex;

        // The saved address now reaches another server: its document must not reach this helper as an update.
        h.Api.Identity = () => new(DirectConnectionServerIdentityOutcome.Identity, OtherServerId);
        h.Api.Capability = () => new(DirectConnectionsCapabilityOutcome.Document, Capability(nodeKey: OtherApiNodeKey), "\"other\"");
        h.Service.Refetch();
        await h.SettleAsync();
        Assert.Empty(h.Engine.Updates);
        Assert.Equal(2, h.Engine.Starts.Count);
        Assert.NotEqual(first, h.Engine.Current);
        Assert.NotEqual(firstKey, h.Engine.Starts[1].Parameters.NodePrivateKeyHex);
        Assert.Null(h.Engine.Starts[1].Ticket);
        Assert.Equal(h.SavedKey(OtherServerId, "account-1"), h.Engine.Starts[1].Parameters.NodePrivateKeyHex);
        Assert.Equal(new[] { (OtherServerId, "account-1") }, h.Lock.Held);
        Assert.False(h.Service.CanRequestDirect);
        Assert.Contains(h.Unavailable, item => item is { GatewayGeneration: 1, Reason: "helper_stopped" });
    }

    [Fact]
    public async Task DirectConnectionSignOutDeletesTheIdentityScopedKey()
    {
        await using var h = new Harness();
        await h.EnrolledAsync();
        Assert.NotNull(h.SavedKey(ServerId, "account-1"));
        await h.Service.SignOutAsync();
        Assert.Null(h.SavedKey(ServerId, "account-1"));
        Assert.Empty(h.Lock.Held);
    }

    // ---- Item 6: one enrolling instance ----

    [Fact]
    public async Task DirectConnectionInstanceThatCannotTakeTheLockStaysRegular()
    {
        await using var h = new Harness();
        h.Lock.HeldElsewhere.Add((ServerId, "account-1"));
        await h.SignInAsync();
        Assert.Empty(h.Engine.Starts);
        Assert.Empty(h.Api.Enrolls);
        Assert.Null(h.SavedKey(ServerId, "account-1"));
        Assert.Equal(DirectConnectionState.Off, h.Service.Status.State);
        Assert.Equal("another_instance", h.Service.Status.Reason);
        Assert.False(h.Service.CanRequestDirect);

        // The other instance ended: the next refetch takes the lock.
        h.Lock.HeldElsewhere.Clear();
        h.Service.Refetch();
        await h.SettleAsync();
        Assert.Single(h.Engine.Starts);
        Assert.Equal(new[] { (ServerId, "account-1") }, h.Lock.Held);
    }

    [Fact]
    public async Task DirectConnectionLockIsHeldAcrossRestartsAndReleasedWhenDirectStops()
    {
        await using var h = new Harness();
        await h.EnrolledAsync();
        h.Api.Capability = () => new(DirectConnectionsCapabilityOutcome.Document, Capability(coordination: "https://coord.example/dc"), "\"e2\"");
        h.Service.Refetch();
        await h.SettleAsync();
        Assert.Equal(2, h.Engine.Starts.Count);
        Assert.Equal(1, h.Lock.Acquires);
        Assert.Equal(0, h.Lock.Releases);
        Assert.Contains("direct_connections coordination_url_changed", h.Log.Lines);

        h.Api.Capability = () => new(DirectConnectionsCapabilityOutcome.Document, Capability("disabled"), "\"e3\"");
        h.Service.Refetch();
        await h.SettleAsync();
        Assert.Empty(h.Lock.Held);
        Assert.Equal(1, h.Lock.Releases);
    }

    [Fact]
    public async Task DirectConnectionLogPreservesTheEnrollmentCoordinationChangeEventAndItsSource()
    {
        await using var h = new Harness();
        var result = h.Api.NextEnrolled();
        h.Api.EnrollResults.Enqueue(result with
        {
            Enrollment = new(result.Enrollment!.Ticket, result.Enrollment.ExpiresAt, "https://coord.example/dc"),
        });
        await h.SignInAsync();
        h.Engine.RaiseStarted();
        await h.SettleAsync();
        Assert.Contains("direct_connections coordination_url_changed source=enrollment", h.Log.Lines);
    }

    // ---- Item 7: refetch triggers, scope and draining ----

    [Fact]
    public async Task DirectConnectionDrainingHostKeepsTheRunningSessionButStartsNoNewOne()
    {
        await using var h = new Harness();
        await h.EnrolledAsync();
        Assert.True(h.Service.CanStartDirectSession);
        h.Api.Capability = () => new(DirectConnectionsCapabilityOutcome.Document, Capability(hostState: "draining"), "\"drain\"");
        h.Service.Refetch();
        await h.SettleAsync();
        Assert.Equal(0, h.Engine.Stops);
        Assert.Single(h.Engine.Starts);
        Assert.True(h.Service.CanRequestDirect);
        Assert.False(h.Service.CanStartDirectSession);
        Assert.True(h.Service.Status.HostDraining);
        Assert.True(h.Service.TryGetGateway(out _));

        // Available again: new sessions may start.
        h.Api.Capability = () => new(DirectConnectionsCapabilityOutcome.Document, Capability(), "\"back\"");
        h.Service.Refetch();
        await h.SettleAsync();
        Assert.True(h.Service.CanStartDirectSession);
        Assert.False(h.Service.Status.HostDraining);
    }

    [Fact]
    public async Task DirectConnectionHostMismatchRefetchesThenRestartsOrUpdates()
    {
        await using var h = new Harness();
        await h.EnrolledAsync();
        var reads = h.Api.CapabilityETags.Count;

        // The document still names the same host: refetch, then restart the helper with the same key and ticket.
        await h.RaiseAsync(new DirectEngineCoordination("host_mismatch", null, null));
        Assert.Contains("direct_connections coordination_host_mismatch", h.Log.Lines);
        Assert.Equal(reads + 1, h.Api.CapabilityETags.Count);
        Assert.Equal(2, h.Engine.Starts.Count);
        Assert.Equal(h.Engine.Starts[0].Parameters.NodePrivateKeyHex, h.Engine.Starts[1].Parameters.NodePrivateKeyHex);
        Assert.Equal(Ticket(1), h.Engine.Starts[1].Ticket);
        h.Engine.RaiseStarted();
        await h.RaiseAsync(new DirectEngineCoordination("ok", 200, null));

        // The document names a new host: refetch, then update; no restart.
        h.Api.Capability = () => new(DirectConnectionsCapabilityOutcome.Document, Capability(nodeKey: OtherApiNodeKey), "\"moved\"");
        await h.RaiseAsync(new DirectEngineCoordination("host_mismatch", null, null));
        Assert.Equal(2, h.Engine.Starts.Count);
        Assert.Equal(new DirectEngineHostKey(OtherApiNodeKey, TlsPin), Assert.Single(h.Engine.Updates).Update.Host);

        // A second mismatch before coordination succeeds stops direct instead of looping.
        await h.RaiseAsync(new DirectEngineCoordination("host_mismatch", null, null));
        Assert.Equal(DirectConnectionState.Off, h.Service.Status.State);
        Assert.Equal("host_mismatch", h.Service.Status.Reason);
        Assert.Equal(0, h.Engine.Current);
    }

    [Fact]
    public async Task DirectConnectionGatewayPinMismatchRefetchesOncePerInterval()
    {
        await using var h = new Harness();
        await h.EnrolledAsync();
        var reads = h.Api.CapabilityETags.Count;
        h.Service.ReportPinMismatch(99); // Another generation: ignored.
        await h.SettleAsync();
        Assert.Equal(reads, h.Api.CapabilityETags.Count);

        h.Service.ReportPinMismatch(1);
        await h.SettleAsync();
        Assert.Equal(reads + 1, h.Api.CapabilityETags.Count);
        h.Service.ReportPinMismatch(1);
        await h.SettleAsync();
        Assert.Equal(reads + 1, h.Api.CapabilityETags.Count);
        await h.AdvanceAsync(DirectConnectionService.PinMismatchRefetchInterval);
        h.Service.ReportPinMismatch(1);
        await h.SettleAsync();
        Assert.Equal(reads + 2, h.Api.CapabilityETags.Count);
    }

    [Fact]
    public async Task DirectConnectionWakeAndNetworkChangeUseTheSameRefetch()
    {
        await using var h = new Harness();
        await h.EnrolledAsync();
        h.Service.Refetch(); // Wake from sleep.
        await h.SettleAsync();
        h.Service.Refetch(); // Network change.
        await h.SettleAsync();
        Assert.Equal(3, h.Api.CapabilityETags.Count);
        Assert.Equal(3, h.Api.IdentityReads);
        Assert.Single(h.Engine.Starts);
    }

    // ---- Item 3: liveness give-up ----

    [Fact]
    public async Task DirectConnectionHelperThatGaveUpStopsDirectUntilTheAppRestarts()
    {
        await using var h = new Harness();
        await h.EnrolledAsync();
        await h.RaiseAsync(new DirectEngineGaveUp(3));
        Assert.Equal(DirectConnectionState.Unstable, h.Service.Status.State);
        Assert.Equal("engine_unstable", h.Service.Status.Reason);
        Assert.False(h.Service.CanRequestDirect);
        Assert.Equal(0, h.Engine.Current);
        Assert.Empty(h.Lock.Held);

        h.Service.Refetch();
        await h.SettleAsync();
        h.Service.SetAccount(h.Session with { AuthenticationGeneration = 2 });
        await h.SettleAsync();
        Assert.Single(h.Engine.Starts);
        Assert.Equal(DirectConnectionState.Unstable, h.Service.Status.State);
    }

    // ---- Item 8: the direct path became unavailable ----

    [Fact]
    public async Task DirectConnectionPathUnavailableOnRestartStopAndGenerationChange()
    {
        await using var h = new Harness();
        await h.EnrolledAsync();
        await h.RaiseAsync(new DirectEnginePath("direct", PortMapped: false));
        h.Service.PathUnavailable += _ => throw new IOException("test callback failure");
        await h.RaiseAsync(new DirectEngineExited(1, Unexpected: true));
        Assert.Equal(new[] { new DirectPathUnavailable(1, "helper_restarted") }, h.Unavailable);
        Assert.Contains("direct_connections unavailable_handler_error type=IOException", h.Log.Lines);

        h.Engine.RaiseStarted();
        await h.SettleAsync();
        Assert.True(h.Service.TryGetGateway(out var gateway));
        Assert.Equal(2, gateway.Generation);

        await h.Service.SignOutAsync();
        await h.SettleAsync(); // Sign-out completes with the withdrawal; the signal is raised when the loop publishes.
        Assert.Equal(new DirectPathUnavailable(2, "helper_stopped"), h.Unavailable[^1]);
        Assert.Equal(2, h.Unavailable.Count);
    }

    [Fact]
    public async Task DirectConnectionPathNoneLongerThanTheGraceIsUnavailableOnce()
    {
        await using var h = new Harness();
        await h.EnrolledAsync();
        await h.RaiseAsync(new DirectEnginePath("direct", PortMapped: true));
        Assert.Equal(DirectConnectionPathClass.DirectMapped, h.Service.PathClass);
        await h.AdvanceAsync(TimeSpan.FromMinutes(1));
        Assert.Empty(h.Unavailable);

        await h.RaiseAsync(new DirectEnginePath("none", PortMapped: false));
        await h.AdvanceAsync(DirectConnectionService.PathNoneGrace - TimeSpan.FromMilliseconds(1));
        Assert.Empty(h.Unavailable);
        await h.AdvanceAsync(TimeSpan.FromMilliseconds(1));
        Assert.Equal(new[] { new DirectPathUnavailable(1, "path_none") }, h.Unavailable);
        await h.AdvanceAsync(TimeSpan.FromMinutes(1));
        Assert.Single(h.Unavailable);

        // A short loss that recovers within the grace is not reported.
        await h.RaiseAsync(new DirectEnginePath("direct", PortMapped: false));
        await h.RaiseAsync(new DirectEnginePath("none", PortMapped: false));
        await h.AdvanceAsync(TimeSpan.FromSeconds(3));
        await h.RaiseAsync(new DirectEnginePath("direct", PortMapped: false));
        await h.AdvanceAsync(TimeSpan.FromMinutes(1));
        Assert.Single(h.Unavailable);
    }

    [Fact]
    public async Task DirectConnectionRejectionThatReEnrollmentDidNotFixIsUnavailable()
    {
        await using var h = new Harness();
        await h.EnrolledAsync();
        await h.RaiseAsync(new DirectEnginePath("direct", PortMapped: false));
        await h.RaiseAsync(new DirectEngineCoordination("rejected", 401, null));
        Assert.Empty(h.Unavailable); // The first one enrolls again.
        Assert.Equal(2, h.Api.Enrolls.Count);
        await h.RaiseAsync(new DirectEngineCoordination("rejected", 401, null));
        Assert.Equal(new[] { new DirectPathUnavailable(1, "coordination_rejected") }, h.Unavailable);
    }

    [Fact]
    public async Task DirectConnectionStatusAndLogCarryNoGatewaySecret()
    {
        await using var h = new Harness();
        await h.EnrolledAsync();
        await h.RaiseAsync(new DirectEngineExited(1, Unexpected: true));
        Assert.DoesNotContain(GatewayToken, h.Service.Status.ToString());
        Assert.DoesNotContain(GatewayToken, h.Log.All);
        Assert.DoesNotContain(PipeName, h.Log.All);
    }
}
