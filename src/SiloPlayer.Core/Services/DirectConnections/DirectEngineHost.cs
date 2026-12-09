using System.Security.Cryptography;
using System.Threading.Channels;

namespace SiloPlayer.Core.Services.DirectConnections;

/// <summary>The gateway of one helper process: its pipe name, its token and its process id. The token is a secret.</summary>
public sealed class DirectEngineGatewayAccess(string pipeName, string token, int processId)
{
    public string PipeName { get; } = pipeName;
    internal string Token { get; } = token;
    public int ProcessId { get; } = processId;
    public override string ToString() => $"DirectEngineGatewayAccess {{ PipeName = {PipeName}, Token = <redacted> }}";
}

/// <summary>One event from the host, tagged with the start it belongs to. <see cref="Gateway"/> is set on <see cref="DirectEngineStarted"/> only.</summary>
public sealed class DirectEngineHostEvent(long instance, DirectEngineEvent @event, DirectEngineGatewayAccess? gateway = null)
{
    public long Instance { get; } = instance;
    public DirectEngineEvent Event { get; } = @event;
    public DirectEngineGatewayAccess? Gateway { get; } = gateway;
    public override string ToString() => $"DirectEngineHostEvent {{ Instance = {Instance}, Event = {Event.GetType().Name} }}";
}

/// <summary>Supervises the engine helper. The service talks to this seam; tests replace it.</summary>
public interface IDirectEngineHost : IAsyncDisposable
{
    /// <summary>Raised from a background thread. Handlers must not block.</summary>
    event Action<DirectEngineHostEvent>? EventReceived;

    /// <summary>Wants a helper with these parameters, replacing any running one. Returns the start's instance number.</summary>
    long Start(DirectEngineStartParameters parameters, string? ticket);

    /// <summary>Stops the helper and stops restarting it.</summary>
    void Stop();

    /// <summary>Sends a new ticket to the helper of <paramref name="instance"/>; also used for any restart of it.</summary>
    void SendTicket(long instance, string ticket);

    void SendUpdate(long instance, DirectEngineUpdate update);
}

/// <summary>Where the helper is and what it must hash to. A later task supplies them from <c>libs/direct-engine/engine.json</c>.</summary>
public sealed record DirectEngineHostOptions(string HelperPath, string ExpectedSha256, string InstallDirectory);

/// <summary>
/// Starts <c>SiloPlayer.DirectEngine.exe</c> after <see cref="DirectEngineFileGuard"/> accepts it, with no arguments, its own directory
/// as working directory and an environment of <c>SystemRoot</c>, <c>windir</c>, <c>TEMP</c> and <c>TMP</c> only, in a kill-on-close job.
/// Every start gets a fresh 32-byte gateway token and a fresh random pipe name. The helper is pinged every <see cref="PingInterval"/>;
/// no <c>pong</c> within <see cref="PongTimeout"/> ends it. After an unexpected exit it is restarted (1 s doubling to 30 s) while a start
/// is wanted; after <see cref="MaxFailures"/> failures within <see cref="FailureWindow"/> it is not started again until the app is.
/// It stops by closing standard input and kills the helper when it has not exited within <see cref="StopGrace"/>. Lifecycle work runs
/// one item at a time on its own loop, and every wait is a <see cref="TimeProvider"/> timer.
/// </summary>
public sealed class DirectEngineHost : IDirectEngineHost
{
    public const string PipeNamePrefix = "SiloPlayer.DirectEngine.";
    public const int MaxFailures = 3;
    public const int MaxStandardErrorBytes = 16 * 1024;
    public static readonly TimeSpan StopGrace = TimeSpan.FromSeconds(3);
    public static readonly TimeSpan KillGrace = TimeSpan.FromSeconds(2);
    public static readonly TimeSpan WriteTimeout = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan MaxRestartDelay = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan PingInterval = TimeSpan.FromSeconds(15);
    public static readonly TimeSpan PongTimeout = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan FailureWindow = TimeSpan.FromMinutes(10);
    /// <summary>A helper that ran this long after <c>started</c> resets the restart delay to 1 s.</summary>
    public static readonly TimeSpan StableRun = TimeSpan.FromSeconds(60);
    internal static readonly string[] EnvironmentNames = ["SystemRoot", "windir", "TEMP", "TMP"];

    private readonly DirectEngineHostOptions _options;
    private readonly IDirectEngineProcessLauncher _launcher;
    private readonly TimeProvider _time;
    private readonly IDirectConnectionLog _log;
    private readonly Func<string, string?> _readEnvironment;
    private readonly Channel<Func<Task>> _work = Channel.CreateUnbounded<Func<Task>>(new() { SingleReader = true });
    private readonly CancellationTokenSource _disposed = new();
    private readonly Task _loop;
    private readonly object _gate = new();
    private readonly List<DateTimeOffset> _failures = [];
    private long _counter, _instance;
    private DirectEngineStartParameters? _desired;
    private string? _ticket;
    private Run? _run;
    private int _restartIndex;
    private ITimer? _restartTimer;
    private bool _gaveUp;

    public event Action<DirectEngineHostEvent>? EventReceived;

    public DirectEngineHost(DirectEngineHostOptions options, IDirectEngineProcessLauncher? launcher = null, TimeProvider? time = null,
        IDirectConnectionLog? log = null)
        : this(options, launcher ?? JobObjectDirectEngineProcessLauncher.Instance, time ?? TimeProvider.System, log ?? LocalDirectConnectionLog.Instance,
            Environment.GetEnvironmentVariable)
    {
    }

    internal DirectEngineHost(DirectEngineHostOptions options, IDirectEngineProcessLauncher launcher, TimeProvider time, IDirectConnectionLog log,
        Func<string, string?> readEnvironment)
    {
        _options = options;
        _launcher = launcher;
        _time = time;
        _log = log;
        _readEnvironment = readEnvironment;
        _loop = Task.Run(LoopAsync);
    }

    /// <summary>True once the helper failed <see cref="MaxFailures"/> times within <see cref="FailureWindow"/>. Lasts until the app restarts.</summary>
    public bool GaveUp { get { lock (_gate) return _gaveUp; } }

    /// <summary>Exactly the four variables the helper may see, from the app's own environment.</summary>
    internal static IReadOnlyDictionary<string, string> BuildEnvironment(Func<string, string?> read)
    {
        var environment = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in EnvironmentNames)
            if (read(name) is { Length: > 0 } value) environment[name] = value;
        return environment;
    }

    /// <summary>A pipe name nobody can guess: the fixed prefix and 128 random bits.</summary>
    internal static string NewPipeName() => PipeNamePrefix + Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();

    public long Start(DirectEngineStartParameters parameters, string? ticket)
    {
        long instance;
        bool gaveUp;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed.IsCancellationRequested, this);
            instance = _instance = ++_counter;
            gaveUp = _gaveUp;
            _desired = gaveUp ? null : parameters;
            _ticket = gaveUp ? null : ticket;
            _restartIndex = 0;
            CancelRestartUnsafe();
        }
        Enqueue(async () =>
        {
            await StopRunAsync(graceful: true).ConfigureAwait(false);
            if (gaveUp) Raise(instance, new DirectEngineGaveUp(MaxFailures));
            else await LaunchAsync(instance).ConfigureAwait(false);
        });
        return instance;
    }

    public void Stop()
    {
        lock (_gate)
        {
            if (_disposed.IsCancellationRequested) return;
            _instance = ++_counter;
            _desired = null;
            _ticket = null;
            CancelRestartUnsafe();
        }
        Enqueue(() => StopRunAsync(graceful: true));
    }

    public void SendTicket(long instance, string ticket)
    {
        if (string.IsNullOrEmpty(ticket)) return;
        Run? run;
        lock (_gate)
        {
            if (instance != _instance || _desired == null) return;
            _ticket = ticket;
            run = _run?.Instance == instance ? _run : null;
        }
        run?.Post(DirectEngineProtocol.BuildTicket(ticket));
    }

    public void SendUpdate(long instance, DirectEngineUpdate update)
    {
        if (update.IsEmpty) return;
        Run? run;
        lock (_gate)
        {
            if (instance != _instance || _desired is not { } desired) return;
            // A restart of this instance starts with the updated values.
            _desired = new(desired.CoordinationUrl, desired.Authority, desired.NodePrivateKeyHex, update.Host ?? desired.Host,
                update.StunServers ?? desired.StunServers, update.Policy ?? desired.Policy, desired.PortMapping);
            run = _run?.Instance == instance ? _run : null;
        }
        run?.Post(DirectEngineProtocol.BuildUpdate(update));
    }

    private void Enqueue(Func<Task> item) => _work.Writer.TryWrite(item);

    private async Task LoopAsync()
    {
        await foreach (var item in _work.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            try { await item().ConfigureAwait(false); }
            catch (Exception error) { Log("host_error type=" + error.GetType().Name); }
        }
    }

    private async Task LaunchAsync(long instance)
    {
        DirectEngineStartParameters parameters;
        lock (_gate)
        {
            if (instance != _instance || _desired == null || _disposed.IsCancellationRequested || _run != null || _gaveUp) return;
            parameters = _desired;
        }
        IDirectEngineProcess process;
        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
        var pipe = NewPipeName();
        try
        {
            await using var verified = await DirectEngineFileGuard.OpenVerifiedAsync(_options.HelperPath, _options.InstallDirectory,
                _options.ExpectedSha256, _disposed.Token).ConfigureAwait(false);
            var path = verified.Name;
            process = _launcher.Start(new(path, Path.GetDirectoryName(path)!, BuildEnvironment(_readEnvironment)));
        }
        catch (DirectEngineLaunchRefusedException refused)
        {
            Log("launch_refused reason=" + refused.Reason);
            Raise(instance, new DirectEngineLaunchRefused(refused.Reason));
            return;
        }
        catch (OperationCanceledException) when (_disposed.IsCancellationRequested) { return; }
        catch (Exception error)
        {
            Log("launch_failed type=" + error.GetType().Name);
            Raise(instance, new DirectEngineLaunchRefused("launch_failed"));
            ScheduleRestart(instance, stableRun: false);
            return;
        }

        var run = new Run(this, instance, process, new DirectEngineGatewayAccess(pipe, token, process.Id), parameters);
        lock (_gate)
        {
            if (instance != _instance || _desired == null || _disposed.IsCancellationRequested)
            {
                run.Abandon();
                return;
            }
            _run = run;
            // The start message is the first line; tickets and updates sent from now on queue behind it.
            run.Post(DirectEngineProtocol.BuildStart(parameters, pipe, token, _ticket));
        }
        Log("launched instance=" + instance + " pid=" + process.Id);
        run.Begin();
    }

    private async Task StopRunAsync(bool graceful)
    {
        Run? run;
        lock (_gate)
        {
            run = _run;
            _run = null;
        }
        if (run == null) return;
        run.Stopping = true;
        run.CloseInput();
        if (graceful && !await WaitExitAsync(run.Process.Exited, StopGrace).ConfigureAwait(false))
        {
            Log("stop_timeout instance=" + run.Instance);
            run.Kill();
            await WaitExitAsync(run.Process.Exited, KillGrace).ConfigureAwait(false);
        }
        else if (!graceful)
        {
            run.Kill();
        }
        var code = run.Process.Exited.IsCompletedSuccessfully ? run.Process.Exited.Result : (int?)null;
        await run.FinishAsync().ConfigureAwait(false);
        Log("stopped instance=" + run.Instance + " code=" + (code?.ToString() ?? "none"));
        Raise(run.Instance, new DirectEngineExited(code, Unexpected: false));
    }

    private async Task<bool> WaitExitAsync(Task exited, TimeSpan bound)
    {
        if (exited.IsCompleted) return true;
        using var cancel = new CancellationTokenSource();
        var delay = Task.Delay(bound, _time, cancel.Token);
        var first = await Task.WhenAny(exited, delay).ConfigureAwait(false);
        cancel.Cancel();
        return first == exited;
    }

    /// <summary>The helper ended on its own (or after a protocol failure or a missed pong).</summary>
    private void OnExited(Run run)
    {
        Enqueue(async () =>
        {
            lock (_gate)
            {
                if (!ReferenceEquals(_run, run)) return; // Already stopped or replaced.
                _run = null;
            }
            var code = run.Process.Exited.IsCompletedSuccessfully ? run.Process.Exited.Result : (int?)null;
            var now = _time.GetUtcNow();
            var stable = run.StartedAt is { } started && now - started >= StableRun;
            await run.FinishAsync().ConfigureAwait(false);
            Log("exited instance=" + run.Instance + " code=" + (code?.ToString() ?? "none"));
            Raise(run.Instance, new DirectEngineExited(code, Unexpected: true));
            int failures;
            lock (_gate)
            {
                _failures.Add(now);
                _failures.RemoveAll(at => now - at >= FailureWindow);
                failures = _failures.Count;
                if (failures >= MaxFailures)
                {
                    _gaveUp = true;
                    _desired = null;
                    _ticket = null;
                    CancelRestartUnsafe();
                }
            }
            if (failures >= MaxFailures)
            {
                Log("gave_up failures=" + failures);
                Raise(run.Instance, new DirectEngineGaveUp(failures));
                return;
            }
            ScheduleRestart(run.Instance, stable);
        });
    }

    private void ScheduleRestart(long instance, bool stableRun)
    {
        lock (_gate)
        {
            if (instance != _instance || _desired == null || _disposed.IsCancellationRequested || _gaveUp) return;
            if (stableRun) _restartIndex = 0;
            var delay = TimeSpan.FromSeconds(Math.Min(MaxRestartDelay.TotalSeconds, Math.Pow(2, _restartIndex)));
            _restartIndex = Math.Min(_restartIndex + 1, 16);
            CancelRestartUnsafe();
            Log("restart instance=" + instance + " delay_ms=" + (long)delay.TotalMilliseconds);
            _restartTimer = _time.CreateTimer(_ => Enqueue(() => LaunchAsync(instance)), null, delay, Timeout.InfiniteTimeSpan);
        }
    }

    private void CancelRestartUnsafe()
    {
        _restartTimer?.Dispose();
        _restartTimer = null;
    }

    private void Raise(long instance, DirectEngineEvent @event, DirectEngineGatewayAccess? gateway = null)
    {
        var handlers = EventReceived;
        if (handlers == null) return;
        var item = new DirectEngineHostEvent(instance, @event, gateway);
        foreach (Action<DirectEngineHostEvent> handler in handlers.GetInvocationList())
        {
            try { handler(item); }
            catch (Exception error) { Log("event_handler_error type=" + error.GetType().Name); }
        }
    }

    private void Log(string message, IEnumerable<string?>? secrets = null)
        => _log.Write("direct_engine " + DirectConnectionLogRedaction.Redact(message, secrets));

    public async ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            if (_disposed.IsCancellationRequested) return;
            _disposed.Cancel();
            _instance = ++_counter;
            _desired = null;
            _ticket = null;
            CancelRestartUnsafe();
        }
        Enqueue(() => StopRunAsync(graceful: false));
        _work.Writer.TryComplete();
        await _loop.ConfigureAwait(false);
    }

    /// <summary>One process of one start: its writer queue, reader, standard-error buffer, liveness and exit watch.</summary>
    private sealed class Run(DirectEngineHost host, long instance, IDirectEngineProcess process, DirectEngineGatewayAccess gateway,
        DirectEngineStartParameters parameters)
    {
        private readonly Channel<byte[]> _outbox = Channel.CreateUnbounded<byte[]>(new() { SingleReader = true });
        private readonly CancellationTokenSource _cancel = new();
        private readonly MemoryStream _standardError = new();
        private readonly object _livenessGate = new();
        private Task _errorDrain = Task.CompletedTask;
        private long _standardErrorTotal;
        private int _failed, _finished;
        private ITimer? _pingTimer, _pongDeadline;
        private ulong _pingId, _awaitedPong;
        public long Instance { get; } = instance;
        public IDirectEngineProcess Process { get; } = process;
        public volatile bool Stopping;
        public DateTimeOffset? StartedAt;

        public void Post(byte[] line) => _outbox.Writer.TryWrite(line);

        public void Begin()
        {
            _ = Task.Run(WriteLoopAsync);
            _ = Task.Run(ReadLoopAsync);
            _errorDrain = Task.Run(DrainErrorAsync);
            _ = WatchExitAsync();
        }

        private async Task WatchExitAsync()
        {
            try { await Process.Exited.ConfigureAwait(false); } catch { }
            if (!Stopping) host.OnExited(this);
        }

        private async Task WriteLoopAsync()
        {
            try
            {
                await foreach (var line in _outbox.Reader.ReadAllAsync(_cancel.Token).ConfigureAwait(false))
                {
                    using var timeout = new CancellationTokenSource(WriteTimeout, host._time);
                    using var linked = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, _cancel.Token);
                    await Process.StandardInput.WriteAsync(line, linked.Token).ConfigureAwait(false);
                    await Process.StandardInput.FlushAsync(linked.Token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (_cancel.IsCancellationRequested) { }
            catch (Exception) when (Stopping || _cancel.IsCancellationRequested) { }
            catch (Exception) { Fail("write_failed"); }
        }

        private async Task ReadLoopAsync()
        {
            var buffer = new DirectEngineProtocol.LineBuffer();
            try
            {
                while (true)
                {
                    var line = await DirectEngineProtocol.ReadLineAsync(Process.StandardOutput, buffer, _cancel.Token).ConfigureAwait(false);
                    if (line == null) return;
                    switch (DirectEngineProtocol.ParseEvent(line))
                    {
                        case null:
                            continue; // Unknown event.
                        case DirectEngineStarted started:
                            StartedAt = host._time.GetUtcNow();
                            host.Log($"started instance={Instance} engine={started.EngineVersion} revisions={string.Join(",", started.ProtocolRevisions)}");
                            StartLiveness();
                            host.Raise(Instance, started, gateway);
                            break;
                        case DirectEnginePong pong:
                            OnPong(pong.Id);
                            break;
                        case DirectEngineLog log:
                            var message = DirectConnectionLogRedaction.Redact(log.Message, Secrets());
                            host.Log("helper level=" + DirectConnectionLogRedaction.Redact(log.Level) + " msg=" + message, Secrets());
                            host.Raise(Instance, log with { Message = message });
                            break;
                        case DirectEngineError error:
                            var detail = DirectConnectionLogRedaction.Redact(error.Message, Secrets());
                            host.Log("helper_error code=" + DirectConnectionLogRedaction.Redact(error.Code) + " msg=" + detail, Secrets());
                            host.Raise(Instance, error with { Message = detail });
                            break;
                        case var other:
                            host.Raise(Instance, other);
                            break;
                    }
                }
            }
            catch (DirectEngineProtocolException failure) { Fail(failure.Reason); }
            catch (OperationCanceledException) when (_cancel.IsCancellationRequested) { }
            catch (Exception) when (Stopping || _cancel.IsCancellationRequested) { }
            catch (Exception) { Fail("read_failed"); }
        }

        private void StartLiveness()
        {
            lock (_livenessGate)
            {
                if (_finished != 0 || _pingTimer != null) return;
                _pingTimer = host._time.CreateTimer(_ => Ping(), null, PingInterval, PingInterval);
            }
        }

        private void Ping()
        {
            lock (_livenessGate)
            {
                if (_finished != 0 || _pongDeadline != null) return; // One ping at a time; the deadline decides.
                _awaitedPong = ++_pingId;
                _pongDeadline = host._time.CreateTimer(_ => Fail("ping_timeout"), null, PongTimeout, Timeout.InfiniteTimeSpan);
                Post(DirectEngineProtocol.BuildPing(_awaitedPong));
            }
        }

        private void OnPong(ulong id)
        {
            lock (_livenessGate)
            {
                if (id != _awaitedPong || _pongDeadline == null) return;
                _pongDeadline.Dispose();
                _pongDeadline = null;
            }
        }

        private IEnumerable<string?> Secrets()
        {
            string? ticket;
            lock (host._gate) ticket = host._ticket;
            return [gateway.Token, parameters.NodePrivateKeyHex, ticket];
        }

        /// <summary>
        /// Standard error carries nothing by contract. It is drained so a full pipe never blocks the helper, and its first
        /// <see cref="MaxStandardErrorBytes"/> are kept to be logged, redacted, when the process ends (a Go panic, for example).
        /// </summary>
        private async Task DrainErrorAsync()
        {
            var scratch = new byte[4096];
            try
            {
                int read;
                while ((read = await Process.StandardError.ReadAsync(scratch, _cancel.Token).ConfigureAwait(false)) > 0)
                {
                    _standardErrorTotal += read;
                    var room = MaxStandardErrorBytes - (int)_standardError.Length;
                    if (room > 0) _standardError.Write(scratch, 0, Math.Min(room, read));
                }
            }
            catch { }
        }

        private void Fail(string reason)
        {
            if (Stopping || Interlocked.Exchange(ref _failed, 1) != 0) return;
            host.Log("protocol_failure instance=" + Instance + " reason=" + reason);
            host.Raise(Instance, new DirectEngineProtocolFailure(reason));
            Kill();
        }

        public void CloseInput()
        {
            StopLiveness();
            _outbox.Writer.TryComplete();
            try { Process.StandardInput.Dispose(); } catch { }
        }

        public void Kill()
        {
            try { Process.Kill(); } catch { }
        }

        private void StopLiveness()
        {
            lock (_livenessGate)
            {
                _pingTimer?.Dispose();
                _pongDeadline?.Dispose();
                _pingTimer = _pongDeadline = null;
            }
        }

        /// <summary>A process started for a start that was replaced before it was used.</summary>
        public void Abandon()
        {
            Stopping = true;
            Kill();
            _ = FinishAsync();
        }

        /// <summary>After the process ended: log what it wrote to standard error, then release everything.</summary>
        public async Task FinishAsync()
        {
            lock (_livenessGate)
            {
                if (_finished != 0) return;
                _finished = 1;
            }
            StopLiveness();
            _outbox.Writer.TryComplete();
            // The pipe closes with the process; give the drain a moment to read what is left.
            using (var drainWait = new CancellationTokenSource())
            {
                await Task.WhenAny(_errorDrain, Task.Delay(TimeSpan.FromSeconds(1), host._time, drainWait.Token)).ConfigureAwait(false);
                drainWait.Cancel();
            }
            if (_standardErrorTotal > 0)
            {
                var text = System.Text.Encoding.UTF8.GetString(_standardError.GetBuffer(), 0, (int)_standardError.Length);
                host.Log("stderr instance=" + Instance + " bytes=" + _standardErrorTotal + " text=" + DirectConnectionLogRedaction.Redact(text, Secrets()),
                    Secrets());
            }
            _cancel.Cancel();
            try { Process.Dispose(); } catch { }
        }
    }
}
