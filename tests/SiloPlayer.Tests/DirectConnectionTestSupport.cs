using System.Collections.Concurrent;
using System.IO.Pipelines;
using System.Text;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.DirectConnections;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.DirectConnections;

namespace SiloPlayer.Tests;

/// <summary>A clock whose timers fire only when a test advances it.</summary>
internal sealed class DirectConnectionTestClock : TimeProvider
{
    private readonly object _gate = new();
    private readonly List<ClockTimer> _timers = [];
    private DateTimeOffset _now = new(2026, 12, 9, 12, 0, 0, TimeSpan.Zero);

    public override DateTimeOffset GetUtcNow() { lock (_gate) return _now; }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = new ClockTimer(this, callback, state);
        timer.Change(dueTime, period);
        return timer;
    }

    /// <summary>Delays of the armed timers, from now.</summary>
    public IReadOnlyList<TimeSpan> Pending
    {
        get { lock (_gate) return _timers.Where(t => t.Due != null).Select(t => t.Due!.Value - _now).OrderBy(d => d).ToList(); }
    }

    public void Advance(TimeSpan by)
    {
        DateTimeOffset target;
        lock (_gate) target = _now + by;
        while (true)
        {
            ClockTimer? next;
            lock (_gate)
            {
                next = _timers.Where(t => t.Due != null && t.Due <= target).OrderBy(t => t.Due).FirstOrDefault();
                if (next == null) { _now = target; return; }
                _now = next.Due!.Value;
                next.Due = next.Period > TimeSpan.Zero ? _now + next.Period : null;
            }
            next.Fire();
        }
    }

    private sealed class ClockTimer(DirectConnectionTestClock owner, TimerCallback callback, object? state) : ITimer
    {
        public DateTimeOffset? Due;
        public TimeSpan Period;

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            lock (owner._gate)
            {
                if (!owner._timers.Contains(this)) owner._timers.Add(this);
                Period = period == Timeout.InfiniteTimeSpan ? TimeSpan.Zero : period;
                Due = dueTime == Timeout.InfiniteTimeSpan ? null : owner._now + dueTime;
            }
            return true;
        }

        public void Fire() => callback(state);
        public void Dispose() { lock (owner._gate) { Due = null; owner._timers.Remove(this); } }
        public ValueTask DisposeAsync() { Dispose(); return default; }
    }
}

internal sealed class DirectConnectionCaptureLog : IDirectConnectionLog
{
    public ConcurrentQueue<string> Lines { get; } = new();
    public void Write(string message) => Lines.Enqueue(message);
    public string All => string.Join("\n", Lines);
}

internal sealed class DirectConnectionMemoryCredentials : ICredentialStore
{
    public ConcurrentDictionary<(string Server, string Key), string> Values { get; } = new();
    public int Saves;
    public void SaveCredential(string serverUrl, string key, string value) { Saves++; Values[(serverUrl, key)] = value; }
    public string? LoadCredential(string serverUrl, string key) => Values.TryGetValue((serverUrl, key), out var value) ? value : null;
    public void DeleteCredential(string serverUrl, string key) => Values.TryRemove((serverUrl, key), out _);
    public void DeleteAllForServer(string serverUrl)
    {
        foreach (var key in Values.Keys.Where(k => k.Server == serverUrl).ToList()) Values.TryRemove(key, out _);
    }
}

internal static class DirectConnectionSamples
{
    public const string ServerUrl = "https://silo.example/base";
    public const string ApiNodeKey = "nodekey:1111111111111111111111111111111111111111111111111111111111111111";
    public const string OtherApiNodeKey = "nodekey:2222222222222222222222222222222222222222222222222222222222222222";
    public const string DeviceNodeKey = "nodekey:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    public const string SecondDeviceNodeKey = "nodekey:bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
    public const string TlsPin = "q83vEjRWeJCrze8SNFZ4kKvN7xI0VniQq83vEjRWeJA=";
    public const string GatewayToken = "c0ffee00c0ffee00c0ffee00c0ffee00c0ffee00c0ffee00c0ffee00c0ffee00";
    public const string ServerId = "6f1c2d3e-0000-4000-8000-00000000a001";
    public const string OtherServerId = "6f1c2d3e-0000-4000-8000-00000000b002";
    public const string PipeName = "SiloPlayer.DirectEngine.00112233445566778899aabbccddeeff";
    public const int HelperProcessId = 4242;

    public static DirectConnectionsCapability Capability(string state = "available", bool allowed = true, string hostState = "available",
        string protocol = "1", string coordination = "/api/v2/direct-connections", string nodeKey = ApiNodeKey,
        IReadOnlyList<string>? stun = null, bool? ack = true, int? window = 16)
        => new("7", state, allowed, protocol, coordination, TlsPin, stun ?? ["stun.example:3478"], ack, window,
            [new DirectConnectionHost("api", nodeKey, hostState)]);

    /// <summary>A ticket shaped like a real one; tests check it never reaches a log.</summary>
    public static string Ticket(int n) => $"dct{n}_Q2hhbmdlTWVUaWNrZXRTZWNyZXRWYWx1ZTAxMjM0NTY3ODk";
}

/// <summary>A scripted <see cref="IDirectConnectionsApi"/>.</summary>
internal sealed class FakeDirectConnectionsApi(DirectConnectionTestClock clock) : IDirectConnectionsApi
{
    public bool SessionCurrent = true;
    public Func<DirectConnectionsCapabilityRead> Capability = () => new(DirectConnectionsCapabilityOutcome.Document, DirectConnectionSamples.Capability(), "\"etag-1\"");
    public Queue<DirectConnectionEnrollResult> EnrollResults { get; } = new();
    public TaskCompletionSource<DirectConnectionEnrollResult>? PendingEnroll;
    public TaskCompletionSource<DirectConnectionWithdrawOutcome>? PendingWithdraw;
    public Func<DirectConnectionServerIdentityRead> Identity = () => new(DirectConnectionServerIdentityOutcome.Identity, DirectConnectionSamples.ServerId);
    public int IdentityReads;
    public List<string?> CapabilityETags { get; } = [];
    public List<(DirectConnectionSession Session, string Key, string Path, CancellationToken Ct)> Enrolls { get; } = [];
    public List<(DirectConnectionSession Session, CancellationToken Ct)> Withdrawals { get; } = [];
    private int _tickets;

    public DirectConnectionEnrollResult NextEnrolled(TimeSpan? lease = null)
        => new(DirectConnectionEnrollOutcome.Enrolled,
            new DirectConnectionEnrollment(DirectConnectionSamples.Ticket(++_tickets), clock.GetUtcNow() + (lease ?? TimeSpan.FromMinutes(10)), "/api/v2/direct-connections"));

    public DirectConnectionSession? CaptureSession(string accountId) => new(DirectConnectionSamples.ServerUrl, accountId, 1);
    public bool IsCurrentSession(DirectConnectionSession session) => SessionCurrent;

    public Task<DirectConnectionsCapabilityRead> GetCapabilityAsync(DirectConnectionSession session, string? etag, CancellationToken ct)
    {
        CapabilityETags.Add(etag);
        return Task.FromResult(Capability());
    }

    public Task<DirectConnectionServerIdentityRead> GetServerIdentityAsync(DirectConnectionSession session, CancellationToken ct)
    {
        IdentityReads++;
        return Task.FromResult(Identity());
    }

    public Task<DirectConnectionEnrollResult> EnrollAsync(DirectConnectionSession session, string nodeKey, string connectionPath, CancellationToken ct)
    {
        Enrolls.Add((session, nodeKey, connectionPath, ct));
        if (PendingEnroll is { } pending) { PendingEnroll = null; return pending.Task; }
        return Task.FromResult(EnrollResults.Count > 0 ? EnrollResults.Dequeue() : NextEnrolled());
    }

    public Task<DirectConnectionWithdrawOutcome> WithdrawAsync(DirectConnectionSession session, CancellationToken ct)
    {
        Withdrawals.Add((session, ct));
        if (PendingWithdraw is { } pending)
        {
            ct.Register(() => pending.TrySetCanceled(ct));
            return pending.Task;
        }
        return Task.FromResult(DirectConnectionWithdrawOutcome.Withdrawn);
    }
}

/// <summary>A scripted helper host: records what the service asks and raises the events a test chooses.</summary>
internal sealed class FakeDirectEngineHost : IDirectEngineHost
{
    private long _counter;
    public long Current;
    public int Stops;
    public List<(long Instance, DirectEngineStartParameters Parameters, string? Ticket)> Starts { get; } = [];
    public List<(long Instance, string Ticket)> Tickets { get; } = [];
    public List<(long Instance, DirectEngineUpdate Update)> Updates { get; } = [];
    public event Action<DirectEngineHostEvent>? EventReceived;

    public long Start(DirectEngineStartParameters parameters, string? ticket)
    {
        Current = ++_counter;
        Starts.Add((Current, parameters, ticket));
        return Current;
    }

    public void Stop() { Stops++; Current = 0; }
    public void SendTicket(long instance, string ticket) => Tickets.Add((instance, ticket));
    public void SendUpdate(long instance, DirectEngineUpdate update) => Updates.Add((instance, update));

    public void Raise(DirectEngineEvent @event, DirectEngineGatewayAccess? gateway = null, long? instance = null)
        => EventReceived?.Invoke(new DirectEngineHostEvent(instance ?? Current, @event, gateway));

    public void RaiseStarted(string nodeKey = DirectConnectionSamples.DeviceNodeKey, string revision = "1",
        string token = DirectConnectionSamples.GatewayToken, string pipe = DirectConnectionSamples.PipeName,
        int processId = DirectConnectionSamples.HelperProcessId)
        => Raise(new DirectEngineStarted(1, nodeKey, 50000, "test", [revision]), new DirectEngineGatewayAccess(pipe, token, processId));

    public ValueTask DisposeAsync() => default;
}

/// <summary>A process made of pipes. Lines the host writes are read back; lines a test writes are the helper's output.</summary>
internal sealed class FakeDirectEngineProcess : IDirectEngineProcess
{
    private readonly Pipe _input = new(), _output = new(), _error = new();
    private readonly TaskCompletionSource<int> _exited = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _inputClosed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public System.Threading.Channels.Channel<string> InputLines { get; } = System.Threading.Channels.Channel.CreateUnbounded<string>();
    public bool ExitOnInputClose = true;
    public int Kills;
    public DirectEngineLaunchSpec? Spec;

    private static int _ids = 9000;
    public int Id { get; } = Interlocked.Increment(ref _ids);

    public FakeDirectEngineProcess()
    {
        StandardInput = _input.Writer.AsStream();
        StandardOutput = _output.Reader.AsStream();
        StandardError = _error.Reader.AsStream();
        _ = Task.Run(ReadInputAsync);
    }

    public Stream StandardInput { get; }
    public Stream StandardOutput { get; }
    public Stream StandardError { get; }
    public Task<int> Exited => _exited.Task;
    public Task InputClosed => _inputClosed.Task;

    private async Task ReadInputAsync()
    {
        using var reader = new StreamReader(_input.Reader.AsStream(), Encoding.UTF8);
        while (await reader.ReadLineAsync() is { } line) InputLines.Writer.TryWrite(line);
        InputLines.Writer.TryComplete();
        _inputClosed.TrySetResult();
        if (ExitOnInputClose) Exit(0);
    }

    public async Task<string> NextInputAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        return await InputLines.Reader.ReadAsync(timeout.Token);
    }

    public async Task WriteOutputAsync(string text)
    {
        await _output.Writer.WriteAsync(Encoding.UTF8.GetBytes(text));
        await _output.Writer.FlushAsync();
    }

    public async Task WriteErrorAsync(string text)
    {
        await _error.Writer.WriteAsync(Encoding.UTF8.GetBytes(text));
        await _error.Writer.FlushAsync();
    }

    private int _exitedOnce;

    public void Exit(int code)
    {
        if (Interlocked.Exchange(ref _exitedOnce, 1) != 0) return;
        _output.Writer.Complete();
        _error.Writer.Complete();
        _exited.TrySetResult(code);
    }

    public void Kill() { Interlocked.Increment(ref Kills); Exit(-1); }
    public void Dispose() { }
}

internal sealed class FakeDirectEngineLauncher : IDirectEngineProcessLauncher
{
    public ConcurrentQueue<FakeDirectEngineProcess> Started { get; } = new();
    public Func<FakeDirectEngineProcess> Create = () => new();
    public int Count => Started.Count;

    public IDirectEngineProcess Start(DirectEngineLaunchSpec spec)
    {
        var process = Create();
        process.Spec = spec;
        Started.Enqueue(process);
        return process;
    }

    public FakeDirectEngineProcess Last => Started.Last();
}

/// <summary>An instance lock a test can hold "in another instance".</summary>
internal sealed class FakeDirectConnectionInstanceLock : IDirectConnectionInstanceLock
{
    public readonly HashSet<(string ServerId, string AccountId)> HeldElsewhere = [];
    public readonly List<(string ServerId, string AccountId)> Held = [];
    public int Acquires, Releases;

    public IDisposable? TryAcquire(string serverId, string accountId)
    {
        Acquires++;
        if (HeldElsewhere.Contains((serverId, accountId))) return null;
        Held.Add((serverId, accountId));
        return new Release(this, (serverId, accountId));
    }

    private sealed class Release(FakeDirectConnectionInstanceLock owner, (string, string) scope) : IDisposable
    {
        private bool _done;
        public void Dispose()
        {
            if (_done) return;
            _done = true;
            owner.Releases++;
            owner.Held.Remove(scope);
        }
    }
}

internal static class DirectConnectionWait
{
    /// <summary>Waits for work on other threads (the host's loops). Fails after ten seconds.</summary>
    public static async Task UntilAsync(Func<bool> condition, string what)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException("Timed out waiting for " + what);
            await Task.Delay(10);
        }
    }
}
