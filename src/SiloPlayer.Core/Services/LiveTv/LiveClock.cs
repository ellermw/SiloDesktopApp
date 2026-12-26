namespace SiloPlayer.Core.Services.LiveTv;

/// <summary>
/// Time and the one thread the live channel logic runs on. The session, the tuner and the lineup
/// are state machines without a lock: everything that reaches them, a timer or the answer of a
/// request, comes through the same clock.
/// </summary>
public interface ILiveClock
{
    /// <summary>The device's wall clock in milliseconds since 1970. It moves on while the device sleeps.</summary>
    long NowMs { get; }

    /// <summary>Runs <paramref name="run"/> on the clock's thread, after what it is doing now.</summary>
    void Post(Action run);

    /// <summary>Runs <paramref name="run"/> on the clock's thread after a wait, unless the result is disposed first.</summary>
    IDisposable After(double delayMs, Action run);
}

/// <summary>The clock on a thread with a synchronization context: the app's UI thread.</summary>
public sealed class SynchronizationContextLiveClock(SynchronizationContext context) : ILiveClock
{
    public long NowMs => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    public void Post(Action run) => context.Post(static state => ((Action)state!)(), run);

    public IDisposable After(double delayMs, Action run)
    {
        var wait = new Wait(this, run);
        wait.Arm(delayMs);
        return wait;
    }

    private sealed class Wait(SynchronizationContextLiveClock clock, Action run) : IDisposable
    {
        private readonly object _gate = new();
        private Timer? _timer;
        private bool _over;

        public void Arm(double delayMs)
        {
            lock (_gate)
                _timer = new Timer(static state => ((Wait)state!).Due(), this,
                    TimeSpan.FromMilliseconds(Math.Clamp(Math.Ceiling(delayMs), 0, int.MaxValue)), Timeout.InfiniteTimeSpan);
        }

        private void Due() => clock.Post(() =>
        {
            // Disposed after the timer fired and before this turn: the wait was called off.
            lock (_gate)
            {
                if (_over) return;
                _over = true;
                _timer?.Dispose();
            }
            run();
        });

        public void Dispose()
        {
            lock (_gate)
            {
                _over = true;
                _timer?.Dispose();
            }
        }
    }
}

public static class LiveClockCalls
{
    /// <summary>
    /// Makes a request and brings its outcome back to the clock's thread. Exactly one of the two is
    /// called, always in a later turn, also when the request had already answered.
    /// </summary>
    public static void Observe<T>(this ILiveClock clock, Func<Task<T>> request, Action<T> done, Action<Exception> failed)
    {
        Task<T> task;
        try { task = request(); }
        catch (Exception error) { task = Task.FromException<T>(error); }
        _ = task.ContinueWith(answered => clock.Post(() =>
        {
            if (answered.IsCompletedSuccessfully) done(answered.Result);
            else failed(answered.Exception?.InnerException ?? new OperationCanceledException());
        }), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    /// <summary>As <see cref="Observe{T}"/>, for a request that is given up when it takes longer than <paramref name="deadlineMs"/>.</summary>
    public static void ObserveWithin<T>(this ILiveClock clock, double deadlineMs, Func<CancellationToken, Task<T>> request, Action<T> done, Action<Exception> failed)
    {
        var cancel = new CancellationTokenSource();
        var over = false;
        var timer = clock.After(deadlineMs, () =>
        {
            if (over) return;
            over = true;
            cancel.Cancel();
            failed(new TimeoutException("The request did not answer."));
        });
        void Settle(Action outcome)
        {
            if (over) return;
            over = true;
            timer.Dispose();
            outcome();
        }
        clock.Observe(() => request(cancel.Token), answer => Settle(() => done(answer)), error => Settle(() => failed(error)));
    }
}

/// <summary>
/// The server's clock, as far as the TV answers have shown it: a device whose clock is minutes off
/// still shows what is on air.
/// </summary>
public sealed class TvServerClock(ILiveClock clock)
{
    // A smaller difference is how long the answer took, not the clocks being apart.
    private const double JitterMs = 250;

    /// <summary>Server time minus this device's clock.</summary>
    public double OffsetMs { get; private set; }

    public long NowMs => clock.NowMs + (long)OffsetMs;

    /// <summary>Records <c>server_time</c> from an answer that just arrived.</summary>
    public void Note(DateTimeOffset? serverTime)
    {
        if (serverTime is not { } time || time == default) return;
        var next = (double)(time.ToUnixTimeMilliseconds() - clock.NowMs);
        if (Math.Abs(next - OffsetMs) >= JitterMs) OffsetMs = next;
    }
}
