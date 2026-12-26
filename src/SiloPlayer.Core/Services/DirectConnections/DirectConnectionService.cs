using System.Threading.Channels;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.DirectConnections;

namespace SiloPlayer.Core.Services.DirectConnections;

public enum DirectConnectionState
{
    /// <summary>Regular path: no account, no feature, or a refusal (<see cref="DirectConnectionStatus.Reason"/>).</summary>
    Off,
    /// <summary>The helper is starting (or restarting after an unexpected exit).</summary>
    Starting,
    Enrolling,
    /// <summary>Enrolled and the helper has the ticket. Direct media may be requested while the helper runs.</summary>
    Enrolled,
    /// <summary>Waiting for <c>Retry-After</c> or a retry after a failure.</summary>
    Waiting,
    /// <summary><c>409 direct_device_limit</c>: the account holds 32 enrollments. Shown to the user.</summary>
    DeviceLimit,
    /// <summary><c>401 session_expired</c>: the app's sign-in handling takes over.</summary>
    SessionExpired,
    /// <summary>The helper could not run, or node keys kept conflicting. Looked at again on the next refetch.</summary>
    Failed,
    /// <summary>The helper failed three times within ten minutes. Direct is not used again until the app restarts.</summary>
    Unstable,
}

public enum DirectConnectionPathClass { None, Direct, DirectMapped }

/// <summary>
/// What later code reads. Holds no secret. <see cref="CanRequestDirect"/> covers a running direct session;
/// <see cref="CanStartDirectSession"/> is false as well while the API host is <c>draining</c>.
/// <see cref="ServerUrl"/> is the saved base URL of the signed-in account the service follows; <see cref="ServerSupport"/> says
/// whether that server answered a direct-connections capability document (any state), which is what makes it accept
/// <c>media_transport</c>: true after a document, false when the server has no such document, null before the first answer.
/// </summary>
public sealed record DirectConnectionStatus(DirectConnectionState State, string? Reason, bool CanRequestDirect,
    DirectConnectionPathClass Path, string ConnectionPath, bool CanStartDirectSession = false, bool HostDraining = false,
    long GatewayGeneration = 0, string? ServerUrl = null, bool? ServerSupport = null)
{
    public static readonly DirectConnectionStatus Initial = new(DirectConnectionState.Off, null, false, DirectConnectionPathClass.None,
        DirectConnectionValues.PathAutomatic);
}

/// <summary>
/// The direct path of <see cref="GatewayGeneration"/> is gone: <c>helper_stopped</c>, <c>helper_restarted</c>, <c>path_none</c>
/// (no direct path for <see cref="DirectConnectionService.PathNoneGrace"/>) or <c>coordination_rejected</c> (a rejection that
/// enrolling again did not fix). A session on that generation treats it as "the direct path is unavailable".
/// </summary>
public sealed record DirectPathUnavailable(long GatewayGeneration, string Reason);

/// <summary>
/// Owns the direct-connection lifecycle of the signed-in account, following the official client contract: read the capability and
/// the server identity, take the instance lock, start the helper with the node key, enroll with the public key it answers, hand it
/// each ticket, renew at half the lease, react to every problem code, and withdraw on sign-out. All work runs one message at a time
/// on a single loop; network calls and helper events come back to it as messages, and every wait is a <see cref="TimeProvider"/>
/// timer. Nothing here logs a ticket, key or token.
/// </summary>
public sealed class DirectConnectionService : IAsyncDisposable
{
    public const int MaxNodeKeyConflicts = 3;
    /// <summary>A second <c>host_mismatch</c> before the coordination says <c>ok</c> stops direct until the next refetch trigger.</summary>
    public const int MaxHostMismatches = 2;
    public static readonly TimeSpan MinRenewDelay = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan FailureRetryStart = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan FailureRetryMax = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan RejectionRetryStart = TimeSpan.FromSeconds(2);
    public static readonly TimeSpan WithdrawBound = TimeSpan.FromSeconds(3);
    public static readonly TimeSpan SessionRaceRetry = TimeSpan.FromSeconds(1);
    /// <summary>How long <c>path</c> may stay <c>none</c> while the helper runs before the direct path counts as unavailable.</summary>
    public static readonly TimeSpan PathNoneGrace = TimeSpan.FromSeconds(10);
    /// <summary>A gateway <c>pin_mismatch</c> refetches at most this often.</summary>
    public static readonly TimeSpan PinMismatchRefetchInterval = TimeSpan.FromSeconds(30);

    private readonly IDirectConnectionsApi _api;
    private readonly IDirectEngineHost _engine;
    private readonly DirectConnectionNodeKeyStore _keys;
    private readonly IDirectConnectionInstanceLock _instanceLock;
    private readonly TimeProvider _time;
    private readonly IDirectConnectionLog _log;
    private readonly Channel<Message> _inbox = Channel.CreateUnbounded<Message>(new() { SingleReader = true });
    private readonly CancellationTokenSource _disposed = new();
    private readonly Task _loop;
    private readonly object _publishGate = new();
    private readonly List<DirectPathUnavailable> _pendingUnavailable = [];
    private volatile DirectConnectionStatus _status;
    private DirectConnectionGateway? _publishedGateway;
    private long _handled;

    // Loop-owned state. Only the loop reads or writes these.
    private DirectConnectionSession? _session;
    private bool _sessionRetiring;
    private bool _sessionHasEnrolled;
    private Task _withdrawal = Task.CompletedTask;
    private string _connectionPath;
    private DirectConnectionsCapability? _capability;
    private string? _etag;
    private string? _serverId;
    private bool? _serverSupport;
    private long _capabilityGeneration;
    private CancellationTokenSource? _capabilityCancel;
    private int _refetchFailures;
    private DateTimeOffset? _lastPinRefetch;
    private long _engineInstance;
    private bool _engineStarted;
    private DirectEngineStartParameters? _engineParameters;
    private string? _engineServerId;
    private string? _keyServerId;
    private IDisposable? _lock;
    private (string ServerId, string AccountId)? _lockScope;
    private string? _publicKey;
    private DirectConnectionGateway? _gateway;
    private long _gatewayGeneration;
    private IReadOnlyList<string>? _helperRevisions;
    private DirectConnectionEnrollment? _enrollment;
    private string? _enrollmentKey;
    private long _enrollGeneration, _ticketGeneration, _pathGeneration;
    private CancellationTokenSource? _enrollCancel;
    private bool _enrollInFlight;
    private bool _renewing;
    private bool _draining;
    private bool _gaveUp;
    private bool _restartOnSameHost;
    private bool _pathNoneReported;
    private int _conflicts, _enrollFailures, _rejections, _hostMismatches;
    private DirectConnectionState _state = DirectConnectionState.Off;
    private string? _reason;
    private DirectConnectionPathClass _path = DirectConnectionPathClass.None;
    private ITimer? _refetchTimer, _renewTimer, _expireTimer, _enrollRetryTimer, _pathGraceTimer;

    public event Action? Changed;

    /// <summary>Raised from the service's loop after the state that caused it is published. Handlers must not block.</summary>
    public event Action<DirectPathUnavailable>? PathUnavailable;

    public DirectConnectionService(IDirectConnectionsApi api, IDirectEngineHost engine, DirectConnectionNodeKeyStore keys,
        string? connectionPath = null, TimeProvider? time = null, IDirectConnectionLog? log = null,
        IDirectConnectionInstanceLock? instanceLock = null)
    {
        _api = api;
        _engine = engine;
        _keys = keys;
        _instanceLock = instanceLock ?? NamedMutexDirectConnectionInstanceLock.Instance;
        _time = time ?? TimeProvider.System;
        _log = log ?? LocalDirectConnectionLog.Instance;
        _connectionPath = DirectConnectionValues.NormalizeConnectionPath(connectionPath);
        _status = DirectConnectionStatus.Initial with { ConnectionPath = _connectionPath };
        _engine.EventReceived += OnEngineEvent;
        _loop = Task.Run(LoopAsync);
    }

    public DirectConnectionStatus Status => _status;
    /// <summary>True while enrolled with an unexpired ticket the running helper holds, after its <c>started</c>.</summary>
    public bool CanRequestDirect => _status.CanRequestDirect;
    /// <summary><see cref="CanRequestDirect"/> and the API host is not <c>draining</c>: a new session may ask for <c>direct</c>.</summary>
    public bool CanStartDirectSession => _status.CanStartDirectSession;
    public DirectConnectionPathClass PathClass => _status.Path;
    public string ConnectionPath => _status.ConnectionPath;

    /// <summary>The gateway of the running helper while <see cref="CanRequestDirect"/>. The token in it is a secret.</summary>
    public bool TryGetGateway(out DirectConnectionGateway gateway)
    {
        lock (_publishGate)
        {
            gateway = _publishedGateway!;
            return _publishedGateway != null && _status.CanRequestDirect;
        }
    }

    /// <summary>The signed-in account (sign-in, account or server change). Another account or server first signs the old one out.</summary>
    public void SetAccount(DirectConnectionSession session) => Post(new SetAccountMessage(session));

    /// <summary>
    /// Sign-out: withdraws the enrollment with the ending session while it is still usable (bounded, best effort), stops the
    /// helper and deletes the node key. Completes when the withdrawal has finished or given up.
    /// </summary>
    public Task SignOutAsync() => EndSessionAsync(null, null, replacing: false);

    internal Task EndSessionAsync(DirectConnectionSession? session,
        Func<CancellationToken, Task<DirectConnectionWithdrawOutcome>>? withdrawal, bool replacing)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!Post(new SignOutMessage(done, session, withdrawal, replacing))) done.TrySetResult();
        return done.Task;
    }

    /// <summary>The client-local <c>playback.connection_path</c> changed: enroll again with it.</summary>
    public void SetConnectionPath(string? connectionPath) => Post(new ConnectionPathMessage(DirectConnectionValues.NormalizeConnectionPath(connectionPath)));

    /// <summary>
    /// Read the capability again: a profile change, coming to the foreground, waking from sleep, a network change or a capability
    /// invalidation event.
    /// </summary>
    public void Refetch() => Post(new RefetchMessage());

    /// <summary>The gateway of <paramref name="gatewayGeneration"/> answered <c>502</c> <c>pin_mismatch</c>: refetch (rate-limited).</summary>
    public void ReportPinMismatch(long gatewayGeneration) => Post(new PinMismatchMessage(gatewayGeneration));

    private bool Post(Message message) => _inbox.Writer.TryWrite(message);

    private void OnEngineEvent(DirectEngineHostEvent item) => Post(new EngineMessage(item));

    /// <summary>Test seam: returns once every message posted so far, and every message those produced, has been handled.</summary>
    internal async Task SettleAsync()
    {
        for (var pass = 0; pass < 10_000; pass++)
        {
            var before = Interlocked.Read(ref _handled);
            var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            if (!Post(new DrainMessage(done))) return;
            await done.Task.ConfigureAwait(false);
            if (Interlocked.Read(ref _handled) == before + 1) return;
        }
        throw new InvalidOperationException("The direct connection service did not settle.");
    }

    private async Task LoopAsync()
    {
        await foreach (var message in _inbox.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            try { Handle(message); }
            catch (Exception error)
            {
                if (message is SignOutMessage signOut) signOut.Done.TrySetResult();
                Log("service_error type=" + error.GetType().Name);
            }
            finally
            {
                Interlocked.Increment(ref _handled);
                Publish();
                if (message is DrainMessage drain) drain.Done.TrySetResult();
            }
        }
    }

    private void Handle(Message message)
    {
        if (_disposed.IsCancellationRequested)
        {
            if (message is SignOutMessage pending) pending.Done.TrySetResult();
            return;
        }
        switch (message)
        {
            case SetAccountMessage set: OnSetAccount(set.Session); break;
            case SignOutMessage signOut: OnSignOut(signOut); break;
            case ConnectionPathMessage path: OnConnectionPath(path.Path); break;
            case RefetchMessage: BeginRefetch(); break;
            case PinMismatchMessage pin: OnPinMismatch(pin.Generation); break;
            case CapabilityMessage capability: OnCapability(capability); break;
            case EnrollMessage enroll: OnEnroll(enroll); break;
            case EngineMessage engine: OnEngine(engine.Item); break;
            case TimerMessage timer: OnTimer(timer); break;
            case DrainMessage: break;
        }
    }

    // ---- Account ----

    private void OnSetAccount(DirectConnectionSession session)
    {
        if (!_api.IsCurrentSession(session)) return;
        if (_session is { } current)
        {
            if (current == session) { BeginRefetch(); return; }
            _sessionRetiring = false;
            if (string.Equals(current.ServerUrl, session.ServerUrl, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(current.AccountId, session.AccountId, StringComparison.Ordinal))
            {
                // A new login session of the same account: the node key stays; the old enrollment belonged to the old session.
                StopEngine();
                _session = session;
                _sessionHasEnrolled = false;
                ResetCounters();
                Log("session_renewed");
                BeginRefetch();
                return;
            }
            var hadEnrollment = _sessionHasEnrolled || _enrollInFlight;
            Teardown(current);
            if (hadEnrollment && _api.IsCurrentSession(current))
                BeginWithdrawal(ct => _api.WithdrawAsync(current, ct));
        }
        _session = session;
        _sessionHasEnrolled = false;
        _capability = null;
        _etag = null;
        _serverId = null;
        _serverSupport = null;
        ResetCounters();
        Log("account_set");
        BeginRefetch();
    }

    private void OnSignOut(SignOutMessage message)
    {
        if (_session is not { } session || (message.Session is { } ending && ending != session))
        {
            message.Done.TrySetResult();
            return;
        }
        var hadEnrollment = _sessionHasEnrolled || _enrollInFlight;
        _sessionHasEnrolled = false;
        if (message.Replacing)
        {
            // Keep the old key until SetAccount knows whether the account or server changed.
            _sessionRetiring = true;
            StopEngine();
            CancelCapability();
            DisposeTimer(ref _refetchTimer);
        }
        else
        {
            _session = null;
            _sessionRetiring = false;
            Teardown(session);
        }
        SetState(DirectConnectionState.Off, "signed_out");

        var withdraw = message.Withdrawal;
        if (message.Session == null && _api.IsCurrentSession(session))
            withdraw = ct => _api.WithdrawAsync(session, ct);
        // The server deletes by account and device, so never use the captured
        // authority for a binding that didn't enroll (e.g. another instance owns the lock).
        if (withdraw != null && (message.Session == null || hadEnrollment)) BeginWithdrawal(withdraw, message.Done);
        else message.Done.TrySetResult();
    }

    private void Teardown(DirectConnectionSession session)
    {
        var keyServerId = _keyServerId ?? _engineServerId ?? _serverId;
        StopEngine();
        CancelCapability();
        DisposeTimer(ref _refetchTimer);
        _capability = null;
        _etag = null;
        _serverId = null;
        _serverSupport = null;
        _keyServerId = null;
        if (keyServerId != null)
        {
            try { _keys.Delete(keyServerId, session.AccountId); }
            catch (Exception error) { Log("key_delete_failed type=" + error.GetType().Name); }
        }
    }

    private void BeginWithdrawal(Func<CancellationToken, Task<DirectConnectionWithdrawOutcome>> withdraw, TaskCompletionSource? done = null)
    {
        var previous = _withdrawal;
        _withdrawal = WithdrawAsync();
        async Task WithdrawAsync()
        {
            using var bound = new CancellationTokenSource(WithdrawBound, _time);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(bound.Token, _disposed.Token);
            try
            {
                await previous.WaitAsync(linked.Token).ConfigureAwait(false);
                var outcome = await withdraw(linked.Token).ConfigureAwait(false);
                Log("withdraw outcome=" + outcome);
            }
            catch (OperationCanceledException) { Log("withdraw outcome=timeout"); }
            catch (Exception error) { Log("withdraw outcome=failed type=" + error.GetType().Name); }
            finally { done?.TrySetResult(); }
        }
    }

    private void ResetCounters()
    {
        _conflicts = _enrollFailures = _rejections = _refetchFailures = _hostMismatches = 0;
    }

    // ---- Capability and server identity ----

    private void BeginRefetch()
    {
        if (_sessionRetiring || _session is not { } session) return;
        DisposeTimer(ref _refetchTimer);
        CancelCapability();
        var generation = ++_capabilityGeneration;
        var cancel = _capabilityCancel = CancellationTokenSource.CreateLinkedTokenSource(_disposed.Token);
        var etag = _capability != null ? _etag : null;
        var haveCopy = _capability != null;
        Run(async ct =>
            {
                var read = await _api.GetCapabilityAsync(session, etag, ct).ConfigureAwait(false);
                // The node key and the instance lock are scoped by server_id, so a usable document is applied only with the
                // identity read in the same refetch, on the same session.
                var usable = read.Outcome == DirectConnectionsCapabilityOutcome.Document
                    ? read.Capability?.State == DirectConnectionValues.StateAvailable
                    : read.Outcome == DirectConnectionsCapabilityOutcome.NotModified && haveCopy;
                var identity = usable ? await _api.GetServerIdentityAsync(session, ct).ConfigureAwait(false) : null;
                return (read, identity);
            }, cancel.Token,
            result => new CapabilityMessage(generation, session, result.read, result.identity),
            _ => new CapabilityMessage(generation, session, new(DirectConnectionsCapabilityOutcome.Failed), null));
    }

    private void CancelCapability()
    {
        _capabilityGeneration++;
        _capabilityCancel?.Cancel();
        _capabilityCancel?.Dispose();
        _capabilityCancel = null;
    }

    private void OnPinMismatch(long generation)
    {
        if (_gateway is not { } gateway || gateway.Generation != generation || _capabilityCancel != null) return;
        var now = _time.GetUtcNow();
        if (_lastPinRefetch is { } last && now - last < PinMismatchRefetchInterval) return;
        _lastPinRefetch = now;
        Log("gateway_pin_mismatch");
        BeginRefetch();
    }

    private void OnCapability(CapabilityMessage message)
    {
        if (message.Generation != _capabilityGeneration || _session is not { } session || message.Session != session) return;
        _capabilityCancel?.Dispose();
        _capabilityCancel = null;
        var read = message.Read;
        Log("capability outcome=" + read.Outcome + (read.Status is { } status ? " status=" + status : ""));
        switch (read.Outcome)
        {
            case DirectConnectionsCapabilityOutcome.Document:
                _capability = read.Capability;
                _etag = read.ETag;
                _serverSupport = true;
                Evaluate(session, message.Identity);
                break;
            case DirectConnectionsCapabilityOutcome.NotModified:
                if (_capability == null) { _etag = null; BeginRefetch(); }
                else { _serverSupport = true; Evaluate(session, message.Identity); }
                break;
            case DirectConnectionsCapabilityOutcome.Unsupported:
                _capability = null;
                _etag = null;
                _serverSupport = false;
                Disable("unsupported");
                break;
            case DirectConnectionsCapabilityOutcome.Invalid:
                // Not a document (for example a proxy's catch-all page): the server is not known to accept media_transport.
                _capability = null;
                _etag = null;
                _serverSupport = false;
                Disable("invalid_document");
                break;
            case DirectConnectionsCapabilityOutcome.DependencyUnavailable:
                ScheduleRefetch(read.RetryAfter ?? FailureRetryStart);
                break;
            case DirectConnectionsCapabilityOutcome.SessionExpired:
                StopEngine();
                SetState(DirectConnectionState.SessionExpired, "session_expired");
                break;
            case DirectConnectionsCapabilityOutcome.SessionChanged:
                OnSessionChanged(session, () => ScheduleRefetch(SessionRaceRetry));
                break;
            default:
                ScheduleRefetch(Backoff(ref _refetchFailures, read.RetryAfter));
                break;
        }
    }

    /// <summary>A request found another session. A profile switch races are retried; a session that ended stops direct.</summary>
    private void OnSessionChanged(DirectConnectionSession session, Action retry)
    {
        if (_api.IsCurrentSession(session)) { retry(); return; }
        StopEngine();
        SetState(DirectConnectionState.Off, "session_changed");
    }

    private void ScheduleRefetch(TimeSpan delay)
    {
        DisposeTimer(ref _refetchTimer);
        _refetchTimer = Timer(delay, TimerKind.Refetch, _capabilityGeneration);
    }

    /// <summary>Applies rule 1 to the current document and identity, then starts, updates or stops the helper.</summary>
    private void Evaluate(DirectConnectionSession session, DirectConnectionServerIdentityRead? identity)
    {
        var capability = _capability!;
        var refusal = DirectConnectionRules.Refusal(capability, session.ServerUrl, _helperRevisions, helperRunning: _engineInstance != 0);
        if (refusal != null) { Disable(refusal); return; }
        if (identity is not { Outcome: DirectConnectionServerIdentityOutcome.Identity, ServerId: { } serverId })
        {
            if (identity?.Outcome == DirectConnectionServerIdentityOutcome.SessionChanged)
            {
                OnSessionChanged(session, () => ScheduleRefetch(SessionRaceRetry));
                return;
            }
            // A failed read is not an identity change. Keep the established helper, but do not apply
            // new host parameters or start a helper until the identity is confirmed again.
            if (identity?.Outcome != DirectConnectionServerIdentityOutcome.Failed || _engineInstance == 0 || _engineServerId == null)
                Disable("server_identity");
            ScheduleRefetch(Backoff(ref _refetchFailures, null));
            return;
        }
        _refetchFailures = 0;
        _serverId = serverId;
        if (_engineInstance != 0 && !string.Equals(_engineServerId, serverId, StringComparison.Ordinal))
        {
            // The address now reaches another server: nothing of the running helper applies to it.
            Log("server_identity_changed");
            StopEngine();
        }
        _draining = DirectConnectionRules.IsDraining(capability);
        if (_gaveUp) { SetState(DirectConnectionState.Unstable, "engine_unstable"); return; }
        var coordination = DirectConnectionRules.ResolveCoordinationUrl(session.ServerUrl, capability.CoordinationUrl)!;
        var host = new DirectEngineHostKey(capability.ApiHost!.NodeKey, capability.TlsPin);
        var policy = new DirectEnginePolicy(capability.AckDecimation, capability.ReceiveWindowMib);
        var stun = capability.StunServers;
        if (_engineInstance == 0 || _engineParameters == null)
        {
            _restartOnSameHost = false;
            if (_state is DirectConnectionState.DeviceLimit or DirectConnectionState.Failed or DirectConnectionState.SessionExpired) ResetCounters();
            StartEngine(session, serverId, coordination, host, stun, policy, replaceKey: false);
            return;
        }
        var running = _engineParameters;
        if (running.CoordinationUrl != coordination)
        {
            LogEvent("coordination_url_changed");
            StartEngine(session, serverId, coordination, host, stun, policy, replaceKey: false);
            return;
        }
        if (_restartOnSameHost && running.Host == host)
        {
            // host_mismatch, and the document still names the host the helper has: start it again with the same values.
            _restartOnSameHost = false;
            Log("engine_restart reason=host_mismatch");
            StartEngine(session, serverId, coordination, host, stun, policy, replaceKey: false);
            return;
        }
        _restartOnSameHost = false;
        var update = new DirectEngineUpdate(
            running.Host == host ? null : host,
            running.Policy == policy ? null : policy,
            running.StunServers.SequenceEqual(stun, StringComparer.Ordinal) ? null : stun);
        if (!update.IsEmpty)
        {
            Log("engine_update host=" + (update.Host != null) + " policy=" + (update.Policy != null) + " stun=" + (update.StunServers != null));
            _engineParameters = new(running.CoordinationUrl, running.Authority, running.NodePrivateKeyHex, host, stun, policy, running.PortMapping);
            _engine.SendUpdate(_engineInstance, update);
        }
        if (_engineStarted && _enrollment == null && !_enrollInFlight && _enrollRetryTimer == null) Enroll();
    }

    private void Disable(string reason)
    {
        StopEngine();
        SetState(DirectConnectionState.Off, reason);
    }

    // ---- Engine ----

    private void StartEngine(DirectConnectionSession session, string serverId, Uri coordination, DirectEngineHostKey host,
        IReadOnlyList<string> stun, DirectEnginePolicy policy, bool replaceKey)
    {
        if (_gaveUp) { StopEngine(); SetState(DirectConnectionState.Unstable, "engine_unstable"); return; }
        if (!HoldLock(serverId, session.AccountId))
        {
            StopEngine();
            SetState(DirectConnectionState.Off, "another_instance");
            return;
        }
        var authority = DirectConnectionRules.Authority(session.ServerUrl);
        if (authority == null) { Disable("insecure_server"); return; }
        string keyHex;
        try
        {
            using var key = replaceKey ? _keys.Replace(session.ServerUrl, serverId, session.AccountId)
                : _keys.GetOrCreate(session.ServerUrl, serverId, session.AccountId);
            keyHex = key.ToHex();
            _keyServerId = serverId;
        }
        catch (Exception error)
        {
            Log("key_store_failed type=" + error.GetType().Name);
            StopEngine();
            SetState(DirectConnectionState.Failed, "key_store");
            return;
        }
        // A ticket is kept across a restart only for the same node key.
        var keepTicket = !replaceKey && _engineParameters?.NodePrivateKeyHex == keyHex && IsValid(_enrollment) ? _enrollment : null;
        StopEngine(keepEnrollment: keepTicket != null, keepLock: true);
        _engineParameters = new(coordination, authority, keyHex, host, stun, policy, PortMapping);
        _engineServerId = serverId;
        _engineInstance = _engine.Start(_engineParameters, keepTicket?.Ticket);
        Log("engine_start instance=" + _engineInstance + " replace_key=" + replaceKey);
        SetState(DirectConnectionState.Starting, null);
    }

    /// <summary>Holds the one-enrolling-instance lock for this server identity and account, or says another instance has it.</summary>
    private bool HoldLock(string serverId, string accountId)
    {
        if (_lock != null && _lockScope == (serverId, accountId)) return true;
        ReleaseLock();
        IDisposable? held;
        try { held = _instanceLock.TryAcquire(serverId, accountId); }
        catch (Exception error)
        {
            Log("instance_lock_failed type=" + error.GetType().Name);
            held = null;
        }
        if (held == null)
        {
            Log("instance_lock held_elsewhere");
            return false;
        }
        _lock = held;
        _lockScope = (serverId, accountId);
        return true;
    }

    private void ReleaseLock()
    {
        _lock?.Dispose();
        _lock = null;
        _lockScope = null;
    }

    /// <summary>Port mapping (NAT-PMP, PCP, UPnP) is allowed; a mapped port gives the <see cref="DirectConnectionPathClass.DirectMapped"/> class.</summary>
    internal bool PortMapping { get; init; } = true;

    private void StopEngine(bool keepEnrollment = false, bool keepLock = false)
    {
        if (_engineInstance != 0) _engine.Stop();
        LoseGateway("helper_stopped");
        _engineInstance = 0;
        _engineStarted = false;
        _publicKey = null;
        _draining = false;
        if (!keepEnrollment)
        {
            _engineParameters = null;
            _engineServerId = null;
            ClearEnrollment();
        }
        if (!keepLock) ReleaseLock();
    }

    /// <summary>The running helper's gateway is gone: tell sessions on it, and clear the path.</summary>
    private void LoseGateway(string reason)
    {
        if (_gateway is { } gateway) _pendingUnavailable.Add(new(gateway.Generation, reason));
        _gateway = null;
        _path = DirectConnectionPathClass.None;
        _pathGeneration++;
        _pathNoneReported = false;
        DisposeTimer(ref _pathGraceTimer);
    }

    private void ClearEnrollment()
    {
        _enrollment = null;
        _enrollmentKey = null;
        _enrollGeneration++;
        _ticketGeneration++;
        _enrollCancel?.Cancel();
        _enrollCancel?.Dispose();
        _enrollCancel = null;
        _enrollInFlight = false;
        _renewing = false;
        DisposeTimer(ref _renewTimer);
        DisposeTimer(ref _expireTimer);
        DisposeTimer(ref _enrollRetryTimer);
    }

    private void OnEngine(DirectEngineHostEvent item)
    {
        if (item.Event is DirectEngineGaveUp gaveUp && !_gaveUp)
        {
            // The host refuses to start the helper again whatever instance asked; so does the service, until the app restarts.
            _gaveUp = true;
            Log("engine_gave_up failures=" + gaveUp.Failures);
            StopEngine();
            SetState(DirectConnectionState.Unstable, "engine_unstable");
            return;
        }
        if (item.Instance != _engineInstance || _engineInstance == 0 || _session is not { } session) return;
        switch (item.Event)
        {
            case DirectEngineStarted started:
                _helperRevisions = started.ProtocolRevisions;
                if (_capability == null || !started.ProtocolRevisions.Contains(_capability.ProtocolRevision, StringComparer.Ordinal))
                {
                    Disable("protocol_revision");
                    return;
                }
                if (item.Gateway is not { Token.Length: 64 } access) { Disable("engine_failed"); return; }
                DirectConnectionGateway gateway;
                try { gateway = new(access.PipeName, access.Token, access.ProcessId, ++_gatewayGeneration, session.ServerUrl); }
                catch (ArgumentException) { Disable("engine_failed"); return; }
                LoseGateway("helper_restarted");
                _engineStarted = true;
                _gateway = gateway;
                StartPathGrace();
                if (_enrollment != null && _enrollmentKey != started.NodeKey) ClearEnrollment();
                _publicKey = started.NodeKey;
                if (IsValid(_enrollment) && !_enrollInFlight)
                {
                    _engine.SendTicket(_engineInstance, _enrollment!.Ticket);
                    SetState(DirectConnectionState.Enrolled, null);
                }
                else if (!_enrollInFlight) Enroll();
                break;
            case DirectEnginePath path:
                _path = path.State == "direct"
                    ? path.PortMapped ? DirectConnectionPathClass.DirectMapped : DirectConnectionPathClass.Direct
                    : DirectConnectionPathClass.None;
                if (_path == DirectConnectionPathClass.None) StartPathGrace();
                else
                {
                    _pathGeneration++;
                    _pathNoneReported = false;
                    DisposeTimer(ref _pathGraceTimer);
                }
                break;
            case DirectEngineCoordination { State: "rejected" } coordination:
                Log("coordination_rejected status=" + (coordination.Status?.ToString() ?? "none"));
                if (_enrollInFlight) break; // The enrollment in flight brings a new ticket.
                _enrollment = null;
                _enrollmentKey = null;
                _ticketGeneration++;
                DisposeTimer(ref _renewTimer);
                DisposeTimer(ref _expireTimer);
                SetState(DirectConnectionState.Enrolling, "coordination_rejected");
                // A rejection after enrolling again did not fix it: sessions on this gateway stop using it.
                if (_rejections > 0 && _gateway is { } rejected) _pendingUnavailable.Add(new(rejected.Generation, "coordination_rejected"));
                if (_enrollRetryTimer != null) break;
                if (_rejections++ == 0) Enroll();
                else ScheduleEnrollRetry(Delay(RejectionRetryStart, _rejections - 1));
                break;
            case DirectEngineCoordination { State: "host_mismatch" }:
                LogEvent("coordination_host_mismatch");
                if (++_hostMismatches >= MaxHostMismatches)
                {
                    Disable("host_mismatch");
                    break;
                }
                _restartOnSameHost = true;
                BeginRefetch();
                break;
            case DirectEngineCoordination { State: "ok" }:
                _rejections = 0;
                _hostMismatches = 0;
                break;
            case DirectEngineExited { Unexpected: true }:
                // The host restarts it with backoff; until it says started again, nothing goes through it.
                _engineStarted = false;
                LoseGateway("helper_restarted");
                if (_state == DirectConnectionState.Enrolled) SetState(DirectConnectionState.Starting, "engine_restarting");
                break;
            case DirectEngineLaunchRefused refused:
                Log("engine_refused reason=" + refused.Reason);
                if (refused.Reason == "launch_failed") { _engineStarted = false; SetState(DirectConnectionState.Starting, "engine_restarting"); break; }
                StopEngine();
                SetState(DirectConnectionState.Failed, "engine_" + refused.Reason);
                break;
        }
    }

    private void StartPathGrace()
    {
        if (_pathGraceTimer != null || _pathNoneReported) return;
        _pathGraceTimer = Timer(PathNoneGrace, TimerKind.PathGrace, ++_pathGeneration);
    }

    // ---- Enrollment ----

    private void Enroll()
    {
        if (_session is not { } session || !_engineStarted || _publicKey is not { } key) return;
        if (_enrollInFlight) return;
        DisposeTimer(ref _enrollRetryTimer);
        var generation = ++_enrollGeneration;
        _enrollCancel?.Dispose();
        var cancel = _enrollCancel = CancellationTokenSource.CreateLinkedTokenSource(_disposed.Token);
        _enrollInFlight = true;
        var path = _connectionPath;
        _renewing = IsValid(_enrollment);
        if (!_renewing) SetState(DirectConnectionState.Enrolling, null);
        // DELETE is scoped to the account and device, not the login generation.
        // Don't let it race an enrollment from a replacement login in this app.
        var previousWithdrawal = _withdrawal;
        Run(async ct =>
            {
                await previousWithdrawal.WaitAsync(ct).ConfigureAwait(false);
                return await _api.EnrollAsync(session, key, path, ct).ConfigureAwait(false);
            }, cancel.Token,
            result => new EnrollMessage(generation, result, key, path),
            _ => new EnrollMessage(generation, new(DirectConnectionEnrollOutcome.Failed), key, path));
    }

    private void OnEnroll(EnrollMessage message)
    {
        if (message.Generation != _enrollGeneration || _session is not { } session) return;
        _enrollInFlight = false;
        _enrollCancel?.Dispose();
        _enrollCancel = null;
        var result = message.Result;
        if (result.Outcome == DirectConnectionEnrollOutcome.Enrolled) _sessionHasEnrolled = true;
        Log("enroll outcome=" + result.Outcome + (result.Status is { } status ? " status=" + status : "") +
            (result.Code is { } code ? " code=" + code : ""));
        if (message.Key != _publicKey)
        {
            // The helper restarted with another key: its started event enrolls again.
            if (_engineStarted) Enroll();
            return;
        }
        switch (result.Outcome)
        {
            case DirectConnectionEnrollOutcome.Enrolled:
                OnEnrolled(session, result.Enrollment!, message);
                break;
            case DirectConnectionEnrollOutcome.NodeKeyConflict:
            case DirectConnectionEnrollOutcome.InvalidNodeKey:
                ClearEnrollment();
                if (++_conflicts > MaxNodeKeyConflicts)
                {
                    StopEngine();
                    SetState(DirectConnectionState.Failed, "node_key_conflict");
                    break;
                }
                if (_engineParameters is { } running && _engineServerId is { } serverId)
                    StartEngine(session, serverId, running.CoordinationUrl, running.Host, running.StunServers, running.Policy, replaceKey: true);
                break;
            case DirectConnectionEnrollOutcome.DeviceLimit:
                StopEngine();
                SetState(DirectConnectionState.DeviceLimit, "direct_device_limit");
                break;
            case DirectConnectionEnrollOutcome.CapabilityDisabled:
                _etag = null;
                Disable("capability_disabled");
                break;
            case DirectConnectionEnrollOutcome.SessionExpired:
                StopEngine();
                SetState(DirectConnectionState.SessionExpired, "session_expired");
                break;
            case DirectConnectionEnrollOutcome.PermissionDenied:
                Disable("permission_denied");
                break;
            case DirectConnectionEnrollOutcome.NotFound:
                Disable("not_found");
                break;
            case DirectConnectionEnrollOutcome.DependencyUnavailable:
                ScheduleEnrollRetry(result.RetryAfter ?? FailureRetryStart);
                if (!IsValid(_enrollment)) SetState(DirectConnectionState.Waiting, "dependency_unavailable");
                break;
            case DirectConnectionEnrollOutcome.SessionChanged:
                OnSessionChanged(session, () => ScheduleEnrollRetry(SessionRaceRetry));
                break;
            default:
                ScheduleEnrollRetry(Backoff(ref _enrollFailures, result.RetryAfter));
                if (!IsValid(_enrollment)) SetState(DirectConnectionState.Waiting, "enroll_failed");
                break;
        }
    }

    private void OnEnrolled(DirectConnectionSession session, DirectConnectionEnrollment enrollment, EnrollMessage message)
    {
        var now = _time.GetUtcNow();
        if (enrollment.ExpiresAt <= now)
        {
            ScheduleEnrollRetry(Backoff(ref _enrollFailures, null));
            return;
        }
        _conflicts = _enrollFailures = 0;
        _renewing = false;
        _enrollment = enrollment;
        _enrollmentKey = message.Key;
        var ticketGeneration = ++_ticketGeneration;
        if (enrollment.CoordinationUrl.Length > 0 &&
            DirectConnectionRules.ResolveCoordinationUrl(session.ServerUrl, enrollment.CoordinationUrl) is { } coordination &&
            _engineParameters is { } running && _engineServerId is { } serverId && coordination != running.CoordinationUrl)
        {
            // The answer names another coordination base: restart the helper there with this ticket.
            LogEvent("coordination_url_changed", "source=enrollment");
            StartEngine(session, serverId, coordination, running.Host, running.StunServers, running.Policy, replaceKey: false);
        }
        else
        {
            // While the helper restarts, the host keeps the ticket for the restart.
            _engine.SendTicket(_engineInstance, enrollment.Ticket);
            SetState(_engineStarted ? DirectConnectionState.Enrolled : DirectConnectionState.Starting, _engineStarted ? null : "engine_restarting");
        }
        var half = TimeSpan.FromTicks((enrollment.ExpiresAt - now).Ticks / 2);
        DisposeTimer(ref _renewTimer);
        DisposeTimer(ref _expireTimer);
        _renewTimer = Timer(half < MinRenewDelay ? MinRenewDelay : half, TimerKind.Renew, ticketGeneration);
        _expireTimer = Timer(enrollment.ExpiresAt - now, TimerKind.Expire, ticketGeneration);
        if (message.Path != _connectionPath) Enroll(); // The setting changed while this enrollment ran.
    }

    private void ScheduleEnrollRetry(TimeSpan delay)
    {
        DisposeTimer(ref _enrollRetryTimer);
        _enrollRetryTimer = Timer(delay, TimerKind.EnrollRetry, _enrollGeneration);
    }

    private void OnConnectionPath(string path)
    {
        if (path == _connectionPath) return;
        _connectionPath = path;
        Log("connection_path=" + path);
        if (_engineStarted && !_enrollInFlight) Enroll();
    }

    private bool IsValid(DirectConnectionEnrollment? enrollment) => enrollment != null && enrollment.ExpiresAt > _time.GetUtcNow();

    // ---- Timers ----

    private void OnTimer(TimerMessage timer)
    {
        switch (timer.Kind)
        {
            case TimerKind.Refetch when timer.Generation == _capabilityGeneration:
                _refetchTimer?.Dispose();
                _refetchTimer = null;
                BeginRefetch();
                break;
            case TimerKind.Renew when timer.Generation == _ticketGeneration:
                _renewTimer?.Dispose();
                _renewTimer = null;
                Enroll();
                break;
            case TimerKind.EnrollRetry when timer.Generation == _enrollGeneration:
                _enrollRetryTimer?.Dispose();
                _enrollRetryTimer = null;
                Enroll();
                break;
            case TimerKind.Expire when timer.Generation == _ticketGeneration:
                _expireTimer?.Dispose();
                _expireTimer = null;
                if (_enrollment != null && !IsValid(_enrollment))
                {
                    Log("ticket_expired");
                    _enrollment = null;
                    _enrollmentKey = null;
                    _ticketGeneration++;
                    if (_state == DirectConnectionState.Enrolled) SetState(DirectConnectionState.Enrolling, "ticket_expired");
                }
                break;
            case TimerKind.PathGrace when timer.Generation == _pathGeneration:
                _pathGraceTimer?.Dispose();
                _pathGraceTimer = null;
                if (_path == DirectConnectionPathClass.None && _gateway is { } gateway && !_pathNoneReported)
                {
                    _pathNoneReported = true;
                    Log("path_none_grace_passed");
                    _pendingUnavailable.Add(new(gateway.Generation, "path_none"));
                }
                break;
        }
    }

    private ITimer Timer(TimeSpan delay, TimerKind kind, long generation)
        => _time.CreateTimer(_ => Post(new TimerMessage(kind, generation)), null, delay < TimeSpan.Zero ? TimeSpan.Zero : delay, Timeout.InfiniteTimeSpan);

    private static void DisposeTimer(ref ITimer? timer)
    {
        timer?.Dispose();
        timer = null;
    }

    private static TimeSpan Backoff(ref int failures, TimeSpan? retryAfter)
    {
        var delay = Delay(FailureRetryStart, failures);
        failures = Math.Min(failures + 1, 16);
        return retryAfter is { } server && server > delay ? server : delay;
    }

    private static TimeSpan Delay(TimeSpan start, int step)
    {
        var value = start.TotalSeconds * Math.Pow(2, Math.Min(step, 16));
        return TimeSpan.FromSeconds(Math.Min(value, FailureRetryMax.TotalSeconds));
    }

    // ---- State ----

    private void SetState(DirectConnectionState state, string? reason)
    {
        if (_state == state && _reason == reason) return;
        _state = state;
        _reason = reason;
        Log("state=" + state + (reason != null ? " reason=" + reason : ""));
    }

    private void Publish()
    {
        var ready = _state == DirectConnectionState.Enrolled && _engineStarted && _gateway != null && IsValid(_enrollment);
        var status = new DirectConnectionStatus(_state, _reason, ready, _path, _connectionPath, ready && !_draining, _draining,
            _gateway?.Generation ?? 0, _session?.ServerUrl, _session != null ? _serverSupport : null);
        bool changed;
        lock (_publishGate)
        {
            changed = status != _status || !ReferenceEquals(_publishedGateway, ready ? _gateway : null);
            _status = status;
            _publishedGateway = ready ? _gateway : null;
        }
        if (_pendingUnavailable.Count > 0)
        {
            var lost = _pendingUnavailable.ToArray();
            _pendingUnavailable.Clear();
            foreach (var item in lost)
            {
                Log("path_unavailable generation=" + item.GatewayGeneration + " reason=" + item.Reason);
                if (PathUnavailable is not { } unavailable) continue;
                foreach (Action<DirectPathUnavailable> handler in unavailable.GetInvocationList())
                {
                    try { handler(item); }
                    catch (Exception error) { LogEvent("unavailable_handler_error", "type=" + error.GetType().Name); }
                }
            }
        }
        if (!changed) return;
        var handlers = Changed;
        if (handlers == null) return;
        foreach (Action handler in handlers.GetInvocationList())
        {
            try { handler(); }
            catch (Exception error) { Log("changed_handler_error type=" + error.GetType().Name); }
        }
    }

    private void Log(string message) => _log.Write("direct_connections " + DirectConnectionLogRedaction.Redact(message));

    // Long, fixed event names resemble base64url; only their details need redaction.
    private void LogEvent(string eventName, string? details = null)
        => _log.Write("direct_connections " + eventName + (details == null ? "" : " " + DirectConnectionLogRedaction.Redact(details)));

    private void Run<T>(Func<CancellationToken, Task<T>> operation, CancellationToken ct, Func<T, Message> onResult, Func<Exception, Message> onError)
    {
        _ = RunAsync();
        async Task RunAsync()
        {
            Message message;
            try { message = onResult(await operation(ct).ConfigureAwait(false)); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception error) { message = onError(error); }
            Post(message);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed.IsCancellationRequested) return;
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Post(new DrainMessage(stopped));
        await stopped.Task.ConfigureAwait(false);
        _engine.EventReceived -= OnEngineEvent;
        _disposed.Cancel();
        _inbox.Writer.TryComplete();
        await _loop.ConfigureAwait(false);
        // The loop has ended: its state is ours now.
        DisposeTimer(ref _refetchTimer);
        DisposeTimer(ref _renewTimer);
        DisposeTimer(ref _expireTimer);
        DisposeTimer(ref _enrollRetryTimer);
        DisposeTimer(ref _pathGraceTimer);
        _capabilityCancel?.Dispose();
        _enrollCancel?.Dispose();
        if (_engineInstance != 0) _engine.Stop();
        _engineInstance = 0;
        ReleaseLock();
        lock (_publishGate)
        {
            _publishedGateway = null;
            _status = _status with { CanRequestDirect = false, CanStartDirectSession = false };
        }
    }

    private enum TimerKind { Refetch, Renew, EnrollRetry, Expire, PathGrace }
    private abstract record Message;
    private sealed record SetAccountMessage(DirectConnectionSession Session) : Message;
    private sealed record SignOutMessage(TaskCompletionSource Done, DirectConnectionSession? Session,
        Func<CancellationToken, Task<DirectConnectionWithdrawOutcome>>? Withdrawal, bool Replacing) : Message;
    private sealed record ConnectionPathMessage(string Path) : Message;
    private sealed record RefetchMessage : Message;
    private sealed record PinMismatchMessage(long Generation) : Message;
    private sealed record CapabilityMessage(long Generation, DirectConnectionSession Session, DirectConnectionsCapabilityRead Read,
        DirectConnectionServerIdentityRead? Identity) : Message;
    private sealed record EnrollMessage(long Generation, DirectConnectionEnrollResult Result, string Key, string Path) : Message;
    private sealed record EngineMessage(DirectEngineHostEvent Item) : Message;
    private sealed record TimerMessage(TimerKind Kind, long Generation) : Message;
    private sealed record DrainMessage(TaskCompletionSource Done) : Message;
}
