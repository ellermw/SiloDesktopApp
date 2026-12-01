namespace SiloPlayer.Tests;

/// <summary>
/// Runs a test body the way the app runs its UI-thread types: every continuation on one thread, one at a time, like the UI dispatcher. xUnit resumes
/// an async test on a pool of worker threads (its <c>AsyncTestSyncContext</c> posts to the runner's multi-threaded context without installing itself),
/// so two continuations the app runs in turn can run at the same time there, and a type that captured the test's first context sees later test code
/// as coming from another thread.
/// </summary>
internal static class UiThread
{
    internal static void Run(Func<Task> body, int timeoutSeconds = 60)
    {
        var previous = SynchronizationContext.Current;
        var ui = new Context();
        SynchronizationContext.SetSynchronizationContext(ui);
        try
        {
            var task = body();
            _ = task.ContinueWith(_ => ui.Complete(), TaskScheduler.Default);
            ui.Run(TimeSpan.FromSeconds(timeoutSeconds));
            task.GetAwaiter().GetResult();
        }
        finally { SynchronizationContext.SetSynchronizationContext(previous); }
    }

    private sealed class Context : SynchronizationContext
    {
        private readonly object _gate = new();
        private readonly Queue<(SendOrPostCallback Callback, object? State)> _queue = new();
        private bool _completed;

        public override void Post(SendOrPostCallback d, object? state)
        {
            lock (_gate)
            {
                if (!_completed) { _queue.Enqueue((d, state)); Monitor.Pulse(_gate); return; }
            }
            // A continuation that arrives after the test body has finished (a released read settling) runs on the pool, never into a stopped queue.
            ThreadPool.QueueUserWorkItem(_ => d(state));
        }

        public override void Send(SendOrPostCallback d, object? state) => throw new NotSupportedException("The test UI thread does not block on itself.");

        public override SynchronizationContext CreateCopy() => this;

        internal void Complete()
        {
            lock (_gate) { _completed = true; Monitor.Pulse(_gate); }
        }

        internal void Run(TimeSpan timeout)
        {
            var deadline = DateTime.UtcNow + timeout;
            while (true)
            {
                (SendOrPostCallback Callback, object? State) work;
                lock (_gate)
                {
                    while (_queue.Count == 0 && !_completed)
                    {
                        var left = deadline - DateTime.UtcNow;
                        if (left <= TimeSpan.Zero || !Monitor.Wait(_gate, left) && _queue.Count == 0 && !_completed)
                            throw new TimeoutException($"The test body did not finish within {timeout.TotalSeconds:0} s on the test UI thread.");
                    }
                    if (_queue.Count == 0) return;
                    work = _queue.Dequeue();
                }
                work.Callback(work.State);
            }
        }
    }
}
