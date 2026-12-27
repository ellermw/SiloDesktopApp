namespace SiloPlayer.Core.Services.Tv;

/// <summary>
/// Runs at most <paramref name="limit"/> requests at a time, the most urgent first (WebUI <c>lib/requestLimiter.ts</c>). One
/// that is cancelled while it waits its turn is not made. How urgent one is is asked as a turn comes free, so a request that
/// becomes more urgent while it waits goes earlier. Lower goes first; equals go in the order they came.
/// </summary>
internal sealed class RequestLimiter(int limit)
{
    private sealed class Waiting(Func<int> priority)
    {
        public Func<int> Priority { get; } = priority;
        // Its turn is taken in place: the request goes out as the one before it ends.
        public TaskCompletionSource Turn { get; } = new();
    }

    private readonly object _gate = new();
    private readonly List<Waiting> _waiting = [];
    private int _running;

    /// <summary>How many run and how many wait.</summary>
    public (int Running, int Waiting) Load { get { lock (_gate) return (_running, _waiting.Count); } }

    public async Task<T> RunAsync<T>(Func<Task<T>> request, Func<int> priority, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        Waiting? place = null;
        lock (_gate)
        {
            if (_running < limit) _running++;
            else _waiting.Add(place = new(priority));
        }
        if (place != null)
        {
            using var cancelled = ct.Register(() =>
            {
                bool waited;
                lock (_gate) waited = _waiting.Remove(place);
                if (waited) place.Turn.TrySetCanceled(ct);
            });
            await place.Turn.Task.ConfigureAwait(false);
        }
        try { return await request().ConfigureAwait(false); }
        finally { Next(); }
    }

    private void Next()
    {
        Waiting? next;
        lock (_gate)
        {
            next = _waiting.MinBy(place => place.Priority());
            if (next == null) _running--;
            else _waiting.Remove(next);
        }
        next?.Turn.TrySetResult();
    }
}
