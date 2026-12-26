using System.Diagnostics;
using System.Reflection;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.DirectConnections;

/// <summary>
/// A real <see cref="DirectConnectionService"/> attached to a real <see cref="DirectMediaRouting"/>, with no server, helper or
/// credentials behind it. <see cref="ForceAsync"/> puts the service's own state fields where a fixture needs them and lets its
/// loop publish them, so the routing and every UI that follows it see an ordinary status change. Nothing reaches a network.
/// </summary>
internal sealed class DirectConnectionUiFake : IAsyncDisposable
{
    internal const string FixtureServer = "https://direct-ui.fixture.invalid";
    internal DirectConnectionService Service { get; }
    internal DirectMediaRouting Routing { get; }
    internal List<string> Persisted { get; } = [];

    internal DirectConnectionUiFake(string? connectionPath = null)
    {
        Service = new DirectConnectionService(new NoApi(), new NoHost(), new DirectConnectionNodeKeyStore(new NoCredentials()),
            connectionPath, log: new NoLog());
        Routing = new DirectMediaRouting(connectionPath, path => { lock (Persisted) Persisted.Add(path); });
    }

    internal void Attach() => Routing.Attach(Service);

    /// <summary>Publishes <paramref name="state"/> for the fixture server; <paramref name="support"/> is its capability answer.</summary>
    internal async Task ForceAsync(DirectConnectionState state, string? reason, bool? support = true)
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var type = typeof(DirectConnectionService);
        type.GetField("_session", flags)!.SetValue(Service, new DirectConnectionSession(FixtureServer, "direct-ui-fixture", 1));
        type.GetField("_serverSupport", flags)!.SetValue(Service, support);
        type.GetField("_state", flags)!.SetValue(Service, state);
        type.GetField("_reason", flags)!.SetValue(Service, reason);
        // An unchanged path is a no-op message; the loop publishes the fields after it.
        Service.SetConnectionPath(Service.ConnectionPath);
        var clock = Stopwatch.StartNew();
        while (!(Service.Status.State == state && Service.Status.Reason == reason && Service.Status.ServerSupport == support))
        {
            if (clock.Elapsed > TimeSpan.FromSeconds(5)) throw new TimeoutException("The direct-connection status was not published.");
            await Task.Delay(20);
        }
    }

    public async ValueTask DisposeAsync()
    {
        Routing.Dispose();
        await Service.DisposeAsync();
    }

    private sealed class NoApi : IDirectConnectionsApi
    {
        public DirectConnectionSession? CaptureSession(string accountId) => null;
        public bool IsCurrentSession(DirectConnectionSession session) => true;
        public Task<DirectConnectionsCapabilityRead> GetCapabilityAsync(DirectConnectionSession session, string? etag, CancellationToken ct)
            => Task.FromResult(new DirectConnectionsCapabilityRead(DirectConnectionsCapabilityOutcome.Failed));
        public Task<DirectConnectionServerIdentityRead> GetServerIdentityAsync(DirectConnectionSession session, CancellationToken ct)
            => throw new InvalidOperationException("The direct-connection UI fixture reads no server identity.");
        public Task<DirectConnectionEnrollResult> EnrollAsync(DirectConnectionSession session, string nodeKey, string connectionPath, CancellationToken ct)
            => throw new InvalidOperationException("The direct-connection UI fixture never enrolls.");
        public Task<DirectConnectionWithdrawOutcome> WithdrawAsync(DirectConnectionSession session, CancellationToken ct)
            => Task.FromResult(DirectConnectionWithdrawOutcome.Withdrawn);
    }

    private sealed class NoHost : IDirectEngineHost
    {
        public event Action<DirectEngineHostEvent>? EventReceived { add { } remove { } }
        public long Start(DirectEngineStartParameters parameters, string? ticket) => throw new InvalidOperationException("No helper in this fixture.");
        public void Stop() { }
        public void SendTicket(long instance, string ticket) { }
        public void SendUpdate(long instance, DirectEngineUpdate update) { }
        public ValueTask DisposeAsync() => default;
    }

    private sealed class NoCredentials : ICredentialStore
    {
        public void SaveCredential(string serverUrl, string key, string value) { }
        public string? LoadCredential(string serverUrl, string key) => null;
        public void DeleteCredential(string serverUrl, string key) { }
        public void DeleteAllForServer(string serverUrl) { }
    }

    private sealed class NoLog : IDirectConnectionLog
    {
        public void Write(string message) { }
    }
}
