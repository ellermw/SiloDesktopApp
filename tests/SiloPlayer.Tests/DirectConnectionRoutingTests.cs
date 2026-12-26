using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.DirectConnections;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.DirectConnections;
using static SiloPlayer.Tests.DirectConnectionSamples;

namespace SiloPlayer.Tests;

/// <summary>
/// A real <see cref="DirectConnectionService"/> with a scripted API and helper, whose gateway is a real pipe served by this test, and
/// a <see cref="DirectMediaRouting"/> attached to it.
/// </summary>
internal sealed class DirectConnectionRoutingRig : IAsyncDisposable
{
    public DirectConnectionTestClock Clock { get; } = new();
    public FakeDirectConnectionsApi Api { get; }
    public FakeDirectEngineHost Engine { get; } = new();
    public DirectConnectionCaptureLog Log { get; } = new();
    public DirectConnectionPipeHttpServer Server { get; } = new();
    public DirectConnectionService Service { get; }
    public DirectMediaRouting Routing { get; }
    public List<string> Persisted { get; } = [];
    public List<DirectOnlyStop> Stops { get; } = [];

    public DirectConnectionRoutingRig(string? connectionPath = null)
    {
        Api = new(Clock);
        Service = new(Api, Engine, new DirectConnectionNodeKeyStore(new DirectConnectionMemoryCredentials()), connectionPath, Clock, Log,
            new FakeDirectConnectionInstanceLock());
        // A test that wants a direct_only start to wait for its first path says so; the others keep the wait short.
        Routing = new DirectMediaRouting(connectionPath, Persisted.Add) { FirstPathWait = TimeSpan.FromMilliseconds(50) };
        Routing.DirectOnlyStopped += Stops.Add;
        Routing.Attach(Service);
    }

    public async Task SignInAsync()
    {
        Service.SetAccount(new DirectConnectionSession(ServerUrl, "account-1", 1));
        await Service.SettleAsync();
    }

    public async Task StartHelperAsync()
    {
        Engine.RaiseStarted(pipe: Server.PipeName, processId: Environment.ProcessId);
        await Service.SettleAsync();
    }

    public async Task EnrolledAsync()
    {
        await SignInAsync();
        await StartHelperAsync();
        Assert.True(Service.CanStartDirectSession);
    }

    public async Task PathAsync(string state = "direct")
    {
        Engine.Raise(new DirectEnginePath(state, false));
        await Service.SettleAsync();
    }

    public async ValueTask DisposeAsync()
    {
        Routing.Dispose();
        await Service.DisposeAsync();
        await Server.DisposeAsync();
    }
}

public sealed class DirectConnectionRoutingTests
{
    private const string OtherServer = "https://other.example";

    [Fact]
    public void DirectConnectionRoutingWithoutAServiceIsTheRegularPath()
    {
        using var routing = new DirectMediaRouting();
        Assert.Equal(DirectMediaRequest.Omitted, routing.ForStart(ServerUrl));
        Assert.Equal(DirectMediaRequest.Omitted, routing.ForReplan(ServerUrl, null));
        Assert.Null(routing.Bind(ServerUrl, "regular", null));
        Assert.False(routing.IsEnrolledFor(ServerUrl));
        Assert.False(routing.CanProbeDirect(ServerUrl));
        Assert.Null(routing.CreateProbeTransport(ServerUrl));
        Assert.Equal(DirectConnectionPathClass.None, routing.PathClass);
    }

    [Fact]
    public void DirectConnectionDirectOnlyWithoutAServiceIsNotEnforced()
    {
        // No helper (or none located): the setting cannot be honoured and the app runs exactly as before.
        using var routing = new DirectMediaRouting(DirectConnectionValues.PathDirectOnly);
        Assert.True(routing.IsDirectOnly);
        Assert.Equal(DirectMediaRequest.Omitted, routing.ForStart(ServerUrl));
        Assert.Null(routing.Bind(ServerUrl, null, null));
    }

    [Theory]
    [InlineData(DirectConnectionsCapabilityOutcome.Unsupported)]
    [InlineData(DirectConnectionsCapabilityOutcome.Invalid)]
    public async Task DirectConnectionRoutingNeverSendsTheFieldToAServerWithoutTheFeature(DirectConnectionsCapabilityOutcome outcome)
    {
        await using var rig = new DirectConnectionRoutingRig();
        rig.Api.Capability = () => new(outcome, Status: 404);
        await rig.SignInAsync();
        Assert.False(rig.Service.Status.ServerSupport);
        Assert.Equal(DirectMediaRequest.Omitted, rig.Routing.ForStart(ServerUrl));
        Assert.Equal(DirectMediaRequest.Omitted, rig.Routing.ForReplan(ServerUrl, null));
        Assert.False(rig.Routing.ServerAcceptsMediaTransport(ServerUrl));
    }

    [Fact]
    public async Task DirectConnectionRoutingAsksForRegularUntilADirectSessionCanStart()
    {
        await using var rig = new DirectConnectionRoutingRig();
        await rig.SignInAsync();
        Assert.True(rig.Service.Status.ServerSupport);
        Assert.False(rig.Service.CanStartDirectSession);
        Assert.Equal(new DirectMediaRequest(DirectMediaTransportValues.Regular, false), rig.Routing.ForStart(ServerUrl));
        Assert.False(rig.Routing.CanProbeDirect(ServerUrl));
        Assert.False(rig.Routing.IsEnrolledFor(ServerUrl));
    }

    [Fact]
    public async Task DirectConnectionRoutingAsksForDirectWhileEnrolled()
    {
        await using var rig = new DirectConnectionRoutingRig();
        await rig.EnrolledAsync();
        Assert.Equal(new DirectMediaRequest(DirectMediaTransportValues.Direct, false), rig.Routing.ForStart(ServerUrl));
        Assert.Equal(new DirectMediaRequest(DirectMediaTransportValues.Direct, false), rig.Routing.ForStart(ServerUrl + "/"));
        Assert.True(rig.Routing.CanProbeDirect(ServerUrl));
        Assert.True(rig.Routing.IsEnrolledFor(ServerUrl));
        // Another server never sees the field: its schema may be closed.
        Assert.Equal(DirectMediaRequest.Omitted, rig.Routing.ForStart(OtherServer));
        Assert.False(rig.Routing.IsEnrolledFor(OtherServer));
    }

    [Fact]
    public async Task DirectConnectionRoutingKeepsADirectSessionsTransportAcrossReplans()
    {
        await using var rig = new DirectConnectionRoutingRig();
        await rig.EnrolledAsync();
        var transport = rig.Routing.Bind(ServerUrl, "direct", null);
        Assert.NotNull(transport);
        Assert.False(transport!.IsUnavailable);
        Assert.Equal(rig.Service.Status.GatewayGeneration, transport.GatewayGeneration);

        Assert.Equal(DirectMediaTransportValues.Direct, rig.Routing.ForReplan(ServerUrl, transport).Field);
        Assert.Same(transport, rig.Routing.Bind(ServerUrl, "direct", transport));
        // A regular session stays regular; the fallback replan is regular.
        Assert.Equal(DirectMediaTransportValues.Regular, rig.Routing.ForReplan(ServerUrl, null).Field);
        Assert.Equal(DirectMediaTransportValues.Regular, rig.Routing.ForReplan(ServerUrl, transport, forceRegular: true).Field);
        // The plan answering regular drops the transport.
        Assert.Null(rig.Routing.Bind(ServerUrl, "regular", transport));
    }

    [Fact]
    public async Task DirectConnectionRegularSessionMayMoveOnlyOnceTheHelperHasAPath()
    {
        await using var rig = new DirectConnectionRoutingRig();
        await rig.EnrolledAsync();
        Assert.Equal(DirectMediaTransportValues.Regular, rig.Routing.ForReplan(ServerUrl, null, mayMoveToDirect: true).Field);
        await rig.PathAsync();
        Assert.Equal(DirectMediaTransportValues.Direct, rig.Routing.ForReplan(ServerUrl, null, mayMoveToDirect: true).Field);
        Assert.Equal(DirectMediaTransportValues.Regular, rig.Routing.ForReplan(ServerUrl, null).Field);
        Assert.Equal(DirectMediaTransportValues.Regular, rig.Routing.ForReplan(ServerUrl, null, forceRegular: true, mayMoveToDirect: true).Field);
        // A session on a lost path does not count as one that may move.
        var transport = rig.Routing.Bind(ServerUrl, "direct", null)!;
        transport.MarkUnavailable(DirectMediaPathClassifier.PathNotReady);
        Assert.Equal(DirectMediaTransportValues.Regular, rig.Routing.ForReplan(ServerUrl, transport, mayMoveToDirect: true).Field);
    }

    [Fact]
    public async Task DirectConnectionPathDownIsReportedBeforeTheSessionLosesIt()
    {
        await using var rig = new DirectConnectionRoutingRig();
        await rig.EnrolledAsync();
        await rig.PathAsync();
        var transport = rig.Routing.Bind(ServerUrl, "direct", null)!;
        Assert.False(rig.Routing.IsPathDown(transport));
        await rig.PathAsync("none");
        // Inside the grace the session still has its transport, but what it waits for is the path.
        Assert.False(transport.IsUnavailable);
        Assert.True(rig.Routing.IsPathDown(transport));
        Assert.False(rig.Routing.IsPathDown(null));
        await rig.PathAsync();
        Assert.False(rig.Routing.IsPathDown(transport));
        transport.MarkUnavailable(DirectMediaPathClassifier.Misdirected);
        Assert.True(rig.Routing.IsPathDown(transport));
    }

    [Fact]
    public async Task DirectConnectionOnlyADirectOnlyStartWaitsForTheFirstPath()
    {
        await using var automatic = new DirectConnectionRoutingRig();
        automatic.Routing.FirstPathWait = TimeSpan.FromMinutes(5);
        await automatic.SignInAsync();
        Assert.True(automatic.Routing.WaitForFirstPathAsync(ServerUrl).IsCompletedSuccessfully);

        await using var rig = new DirectConnectionRoutingRig(DirectConnectionValues.PathDirectOnly);
        rig.Routing.FirstPathWait = TimeSpan.FromMinutes(5);
        Assert.True(rig.Routing.WaitForFirstPathAsync(OtherServer).IsCompletedSuccessfully);
        await rig.SignInAsync();
        var waiting = rig.Routing.WaitForFirstPathAsync(ServerUrl);
        await rig.StartHelperAsync();
        Assert.False(waiting.IsCompleted);
        await rig.PathAsync();
        await waiting.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(rig.Routing.WaitForFirstPathAsync(ServerUrl).IsCompletedSuccessfully);

        // Canceling the start ends its wait; a helper that gave up ends it too.
        await rig.PathAsync("none");
        using var canceled = new CancellationTokenSource();
        var given = rig.Routing.WaitForFirstPathAsync(ServerUrl, canceled.Token);
        canceled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => given);
        var refused = rig.Routing.WaitForFirstPathAsync(ServerUrl);
        rig.Engine.Raise(new DirectEngineGaveUp(3));
        await rig.Service.SettleAsync();
        await refused.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task DirectConnectionRoutingBindsADirectAnswerWithoutAGatewayAsUnavailable()
    {
        await using var rig = new DirectConnectionRoutingRig();
        await rig.SignInAsync();
        var transport = rig.Routing.Bind(ServerUrl, "direct", null);
        Assert.NotNull(transport);
        Assert.True(transport!.IsUnavailable);
        Assert.Equal(DirectMediaPathClassifier.GatewayUnavailable, transport.UnavailableReason);
    }

    [Fact]
    public async Task FailedIdentityRefetchKeepsTheEnrolledGatewayUntilIdentityChanges()
    {
        await using var rig = new DirectConnectionRoutingRig();
        await rig.EnrolledAsync();
        await rig.PathAsync();
        var transport = rig.Routing.Bind(ServerUrl, "direct", null)!;
        rig.Api.Capability = () => new(DirectConnectionsCapabilityOutcome.NotModified);
        rig.Api.Identity = () => new(DirectConnectionServerIdentityOutcome.Failed);
        rig.Service.Refetch();
        await rig.Service.SettleAsync();
        Assert.True(rig.Service.CanRequestDirect);
        Assert.False(transport.IsUnavailable);
        Assert.Same(transport, rig.Routing.Bind(ServerUrl, "direct", transport));
        Assert.Single(rig.Api.Enrolls);

        rig.Api.Identity = () => new(DirectConnectionServerIdentityOutcome.Identity, OtherServerId);
        rig.Clock.Advance(DirectConnectionService.FailureRetryStart);
        await rig.Service.SettleAsync();
        Assert.True(transport.IsUnavailable);
        Assert.False(rig.Service.CanRequestDirect);
    }

    [Fact]
    public async Task DirectConnectionHelperExitMakesItsSessionsUnavailable()
    {
        await using var rig = new DirectConnectionRoutingRig();
        await rig.EnrolledAsync();
        var transport = rig.Routing.Bind(ServerUrl, "direct", null)!;
        var reasons = new List<string>();
        transport.Unavailable += (_, reason) => reasons.Add(reason);

        rig.Engine.Raise(new DirectEngineExited(1, true));
        await rig.Service.SettleAsync();

        Assert.True(transport.IsUnavailable);
        Assert.Single(reasons);
        Assert.Contains(reasons[0], new[] { "helper_restarted", DirectMediaPathClassifier.GatewayRetired });
        Assert.Equal(DirectMediaTransportValues.Regular, rig.Routing.ForReplan(ServerUrl, transport).Field);
    }

    [Fact]
    public async Task DirectConnectionNewHelperGenerationRetiresTheOldTransport()
    {
        await using var rig = new DirectConnectionRoutingRig();
        await rig.EnrolledAsync();
        var first = rig.Routing.Bind(ServerUrl, "direct", null)!;
        var firstGeneration = first.GatewayGeneration;

        await rig.StartHelperAsync();

        Assert.True(first.IsUnavailable);
        Assert.Equal(DirectMediaTransportValues.Regular, rig.Routing.ForReplan(ServerUrl, first).Field);
        var second = rig.Routing.Bind(ServerUrl, "direct", first)!;
        Assert.NotSame(first, second);
        Assert.False(second.IsUnavailable);
        Assert.True(second.GatewayGeneration > firstGeneration);
    }

    [Fact]
    public async Task DirectConnectionPinMismatchAsksTheServiceToRefetch()
    {
        await using var rig = new DirectConnectionRoutingRig();
        await rig.EnrolledAsync();
        var transport = rig.Routing.Bind(ServerUrl, "direct", null)!;
        var reads = rig.Api.CapabilityETags.Count;

        Assert.True(transport.MarkUnavailable(DirectMediaPathClassifier.PinMismatch));
        Assert.False(transport.MarkUnavailable(DirectMediaPathClassifier.PinMismatch));
        await rig.Service.SettleAsync();

        Assert.True(rig.Api.CapabilityETags.Count > reads);
        Assert.Contains("gateway_pin_mismatch", rig.Log.All);
    }

    [Fact]
    public async Task DirectConnectionOtherUnavailableReasonsDoNotRefetch()
    {
        await using var rig = new DirectConnectionRoutingRig();
        await rig.EnrolledAsync();
        var transport = rig.Routing.Bind(ServerUrl, "direct", null)!;
        var reads = rig.Api.CapabilityETags.Count;
        transport.MarkUnavailable(DirectMediaPathClassifier.PathNotReady);
        await rig.Service.SettleAsync();
        Assert.Equal(reads, rig.Api.CapabilityETags.Count);
    }

    [Fact]
    public async Task DirectConnectionRetiredTransportIsLeftAloneByALaterLoss()
    {
        await using var rig = new DirectConnectionRoutingRig();
        await rig.EnrolledAsync();
        var transport = rig.Routing.Bind(ServerUrl, "direct", null)!;
        transport.Retire();
        rig.Engine.Raise(new DirectEngineExited(1, true));
        await rig.Service.SettleAsync();
        Assert.False(transport.IsUnavailable);
    }

    [Fact]
    public async Task DirectConnectionDirectOnlyRefusesToStartWithoutADirectPath()
    {
        await using var rig = new DirectConnectionRoutingRig(DirectConnectionValues.PathDirectOnly);
        await rig.SignInAsync();
        Assert.True(rig.Routing.RequiresDirect(ServerUrl));
        Assert.Equal(new DirectMediaRequest(null, true), rig.Routing.ForStart(ServerUrl));
        Assert.Equal(new DirectMediaRequest(null, true), rig.Routing.ForReplan(ServerUrl, null));
        Assert.True(rig.Routing.ForReplan(ServerUrl, null, forceRegular: true).RefusedDirectOnly);
    }

    [Fact]
    public async Task DirectConnectionDirectOnlyNeverPlaysARegularPlan()
    {
        await using var rig = new DirectConnectionRoutingRig(DirectConnectionValues.PathDirectOnly);
        await rig.EnrolledAsync();
        Assert.Equal(DirectMediaTransportValues.Direct, rig.Routing.ForStart(ServerUrl).Field);
        var terminal = Assert.Throws<PlaybackPlanTerminalException>(() => rig.Routing.Bind(ServerUrl, "regular", null));
        Assert.Equal(DirectMediaRouting.DirectOnlyUnavailableReason, terminal.Reason);
        Assert.Equal("regular_plan", Assert.Single(rig.Stops).Reason);
        Assert.Equal(DirectMediaRouting.DirectOnlyUnavailableText,
            PlaybackFailureDescription.Describe(terminal).Title);
    }

    [Fact]
    public async Task DirectConnectionDirectOnlyDoesNotApplyToAServerWithoutTheFeature()
    {
        await using var rig = new DirectConnectionRoutingRig(DirectConnectionValues.PathDirectOnly);
        rig.Api.Capability = () => new(DirectConnectionsCapabilityOutcome.Unsupported, Status: 404);
        await rig.SignInAsync();
        Assert.False(rig.Routing.RequiresDirect(ServerUrl));
        Assert.Equal(DirectMediaRequest.Omitted, rig.Routing.ForStart(ServerUrl));
        Assert.Null(rig.Routing.Bind(ServerUrl, null, null));
    }

    [Fact]
    public async Task DirectConnectionConnectionPathIsPersistedAndSentToTheService()
    {
        await using var rig = new DirectConnectionRoutingRig();
        var changes = 0;
        rig.Routing.Changed += () => changes++;
        rig.Routing.SetConnectionPath(DirectConnectionValues.PathDirectOnly);
        rig.Routing.SetConnectionPath(DirectConnectionValues.PathDirectOnly);
        await rig.Service.SettleAsync();
        Assert.Equal(new[] { DirectConnectionValues.PathDirectOnly }, rig.Persisted);
        Assert.Equal(DirectConnectionValues.PathDirectOnly, rig.Service.ConnectionPath);
        Assert.True(rig.Routing.IsDirectOnly);
        Assert.True(changes >= 1);

        rig.Routing.SetConnectionPath("something-else");
        await rig.Service.SettleAsync();
        Assert.Equal(DirectConnectionValues.PathAutomatic, rig.Routing.ConnectionPath);
        Assert.Equal(DirectConnectionValues.PathAutomatic, rig.Persisted[^1]);
        Assert.Equal(DirectConnectionValues.PathAutomatic, rig.Service.ConnectionPath);
    }

    [Fact]
    public async Task DirectConnectionPathClassFollowsTheHelper()
    {
        await using var rig = new DirectConnectionRoutingRig();
        await rig.EnrolledAsync();
        rig.Engine.Raise(new DirectEnginePath("direct", true));
        await rig.Service.SettleAsync();
        Assert.Equal(DirectConnectionPathClass.DirectMapped, rig.Routing.PathClass);
        rig.Engine.Raise(new DirectEnginePath("direct", false));
        await rig.Service.SettleAsync();
        Assert.Equal(DirectConnectionPathClass.Direct, rig.Routing.PathClass);
    }

    [Fact]
    public async Task DirectConnectionProbeTransportIsOnlyMadeWhileADirectSessionCouldStart()
    {
        await using var rig = new DirectConnectionRoutingRig();
        await rig.SignInAsync();
        Assert.Null(rig.Routing.CreateProbeTransport(ServerUrl));
        await rig.StartHelperAsync();
        var probe = rig.Routing.CreateProbeTransport(ServerUrl);
        Assert.NotNull(probe);
        Assert.False(probe!.IsUnavailable);
        Assert.Null(rig.Routing.CreateProbeTransport(OtherServer));
    }

    [Theory]
    [InlineData("direct", DirectConnectionPathClass.Direct, "Direct")]
    [InlineData("direct", DirectConnectionPathClass.DirectMapped, "Direct (mapped port)")]
    [InlineData("direct", DirectConnectionPathClass.None, "Direct")]
    [InlineData("regular", DirectConnectionPathClass.Direct, "Regular")]
    [InlineData(null, DirectConnectionPathClass.DirectMapped, "Regular")]
    [InlineData("DIRECT", DirectConnectionPathClass.Direct, "Regular")]
    public void DirectConnectionPathLabelFollowsTheAnswerAndThePathClass(string? answered, DirectConnectionPathClass path, string label)
        => Assert.Equal(label, DirectConnectionPathLabel.For(answered, path));

    [Fact]
    public void DirectConnectionMediaTransportNormalizesUnknownValuesToRegular()
    {
        Assert.Equal("direct", DirectMediaTransportValues.Normalize("direct"));
        Assert.Equal("regular", DirectMediaTransportValues.Normalize(null));
        Assert.Equal("regular", DirectMediaTransportValues.Normalize("local"));
    }
}
