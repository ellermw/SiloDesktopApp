namespace SiloPlayer.Core.Services.Tv;

/// <summary>What a kept answer follows, so an event reaches the answers it is about and no other.</summary>
public enum TvReadGroup
{
    /// <summary>Lists of the lineup: counts, collections, groups, a channel. They change with the lineup revision.</summary>
    Lineup,
    /// <summary>Blocks of the guide, kept by the lineup they were read under. They change with the schedule.</summary>
    GuideBlocks,
    /// <summary>Blocks of On Now, kept by the lineup they were read under. They change with the schedule.</summary>
    OnNowBlocks,
    /// <summary>One channel's own On Now. It changes with the schedule and the lineup.</summary>
    OnNowChannel,
    /// <summary>One program whole. It changes with the schedule.</summary>
    Programs,
}

/// <summary>How a kept answer behaves.</summary>
public sealed record TvReadOptions(TimeSpan StaleAfter)
{
    /// <summary>How long an answer nobody watches is kept, for the way back.</summary>
    public TimeSpan KeepFor { get; init; } = TimeSpan.FromMinutes(5);
    /// <summary>Two timed retries of a failure that may pass by itself. False: one request an asking.</summary>
    public bool Retry { get; init; } = true;
    /// <summary>
    /// How many answers of the group are held at once: as one comes in, those used longest ago go. One that is watched or on its
    /// way stays, so the bound is passed only while those alone are more. 0 has no bound.
    /// </summary>
    public int KeepAtMost { get; init; }
}

/// <summary>
/// One moment of a kept answer. <see cref="Data"/> stays while it is read again and when that fails.
/// <see cref="Error"/> is the last read's failure, until one succeeds.
/// </summary>
public sealed record TvReadState<T>(T? Data, DateTimeOffset AnsweredAt, Exception? Error, DateTimeOffset FailedAt, bool IsFetching, bool IsInvalidated)
    where T : class
{
    /// <summary>When the last answer, or the failure to get one, arrived (this PC's clock); the default before.</summary>
    public DateTimeOffset HeardAt => AnsweredAt > FailedAt ? AnsweredAt : FailedAt;
}

/// <summary>
/// One answer <see cref="TvReadCoordinator"/> keeps: read once for everyone who watches it, kept while it is read again,
/// and read again when it goes stale and somebody watches. Ask the coordinator for it each time rather than keeping one
/// that nobody watches: an answer left alone is let go after a while. <see cref="Changed"/> is raised on the thread the
/// news arrives on, outside every lock; handlers marshal and read <see cref="State"/>.
/// </summary>
public abstract class TvRead
{
    private protected TvRead(TvReadCoordinator owner, TvReadGroup group, TvReadOptions options)
    {
        Owner = owner;
        Group = group;
        Options = options;
    }

    private protected TvReadCoordinator Owner { get; }
    internal TvReadGroup Group { get; }
    internal TvReadOptions Options { get; }
    // The members below are read and written under the coordinator's gate.
    internal int Watchers { get; set; }
    internal DateTimeOffset LeftAt { get; set; }
    internal bool Retired { get; set; }
    /// <summary>Read before it is needed: it waits for what is on screen. Asked for as its turn comes, on any thread.</summary>
    internal volatile bool Ahead;

    public event Action? Changed;
    private protected void Raise()
    {
        Changed?.Invoke();
        if (Group == TvReadGroup.GuideBlocks) Owner.RaiseGuideBlocks();
    }

    /// <summary>The read on its way, or null.</summary>
    internal abstract Task? InFlightLocked { get; }
    internal abstract CancellationToken FlightTokenLocked { get; }
    /// <summary>The last read was refused for what was asked (422): the schedule cannot correct the words of a search.</summary>
    internal abstract bool RefusedLocked { get; }
    internal abstract bool InvalidatedLocked { get; }
    internal abstract bool HasDataLocked { get; }
    /// <summary>When the answer was last asked for, watched or brought.</summary>
    internal abstract DateTimeOffset LastUseLocked { get; }
    internal abstract void InvalidateLocked();
    internal abstract void CancelLocked(List<CancellationTokenSource> cancelled);

    /// <summary>Reads again. A read already on its way is kept, and is the answer. Never throws: see the state.</summary>
    public abstract Task RefreshAsync();
}

public sealed class TvRead<T> : TvRead where T : class
{
    private readonly Func<CancellationToken, Task<T>> _read;
    private readonly Func<T, T, T>? _merge;
    private TvReadState<T> _state = new(null, default, null, default, false, false);
    private Flight? _flight;

    private sealed class Flight(TaskCompletionSource? completion)
    {
        public CancellationTokenSource Cancellation { get; } = new();
        public TaskCompletionSource Done { get; } = completion ?? new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool Invalidated { get; set; }
    }

    internal TvRead(TvReadCoordinator owner, TvReadGroup group, TvReadOptions options, Func<CancellationToken, Task<T>> read, Func<T, T, T>? merge)
        : base(owner, group, options)
    {
        _read = read;
        _merge = merge;
    }

    public TvReadState<T> State { get { lock (Owner.Gate) return _state; } }

    /// <summary>An answer current enough to act on, not a previous answer retained for display during a refresh or failure.</summary>
    public T? FreshData { get { lock (Owner.Gate) return Retired || StaleLocked || _state.IsFetching || _state.Error != null ? null : _state.Data; } }

    internal override Task? InFlightLocked => _flight?.Done.Task;
    internal override CancellationToken FlightTokenLocked => _flight?.Cancellation.Token ?? default;
    internal override bool RefusedLocked => _state.Error is Api.ApiException { StatusCode: 422 };
    internal override bool HasDataLocked => _state.Data != null;
    internal override DateTimeOffset LastUseLocked => LeftAt > _state.AnsweredAt ? LeftAt : _state.AnsweredAt;

    /// <summary>There is no answer, or it is stale: watching it would read it.</summary>
    internal bool NeedsRead { get { lock (Owner.Gate) return StaleLocked; } }

    /// <summary>
    /// Watches the answer: reads it now when there is none or it is stale, and again whenever something changes it, until
    /// the watch is disposed. <paramref name="changed"/> is not called for what is there already.
    /// </summary>
    public TvWatch Watch(Action? changed = null)
    {
        Flight? flight = null;
        lock (Owner.Gate)
        {
            Watchers++;
            if (changed != null) Changed += changed;
            if (!Retired && StaleLocked) flight = BeginLocked();
        }
        if (flight != null) Run(flight);
        return new(this, changed);
    }

    /// <summary>The answer, read when there is none or it is stale, for somebody who does not go on watching.</summary>
    public async Task<T> GetAsync(CancellationToken ct = default)
    {
        using var watch = Watch();
        while (true)
        {
            Task? pending;
            lock (Owner.Gate)
            {
                if (Retired) throw new OperationCanceledException("Live viewer changed.", ct);
                pending = _flight?.Done.Task;
                if (pending == null)
                {
                    if (_state.Error is { } error) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(error);
                    return _state.Data ?? throw new OperationCanceledException("The read was given up.", ct);
                }
            }
            await pending.WaitAsync(ct).ConfigureAwait(false);
        }
    }

    public override Task RefreshAsync() => RefreshAsync(onlyIfNeeded: false);

    /// <summary>Retries a failed read, even with data held, or reads a missing or stale answer.</summary>
    public Task RefreshIfNeededAsync() => RefreshAsync(onlyIfNeeded: true);

    private Task RefreshAsync(bool onlyIfNeeded)
    {
        Flight? started = null;
        Task done;
        lock (Owner.Gate)
        {
            if (Retired || onlyIfNeeded && _state.Error == null && !StaleLocked) return Task.CompletedTask;
            if (_flight == null) started = BeginLocked();
            done = _flight!.Done.Task;
        }
        if (started != null) Run(started);
        return done;
    }

    /// <summary>Changes what is held in place, such as a star that turns before the server has answered. The time it was read stays.</summary>
    internal bool Patch(Func<T, T> patch)
    {
        lock (Owner.Gate)
        {
            if (Retired || _state.Data is not { } data) return false;
            var next = patch(data);
            if (ReferenceEquals(next, data)) return false;
            _state = _state with { Data = next };
        }
        Raise();
        return true;
    }

    /// <summary>Takes an answer another read brought for this one.</summary>
    internal void Put(T data)
    {
        lock (Owner.Gate)
        {
            if (Retired) return;
            if (_state.Data == null) Owner.MakeRoomLocked(this);
            _state = new(MergedLocked(data), Owner.Time.GetUtcNow(), null, default, _flight != null, false);
        }
        Raise();
    }

    internal override bool InvalidatedLocked => _state.IsInvalidated;
    internal override void InvalidateLocked()
    {
        _state = _state with { IsInvalidated = true };
        // Schedule reads already get a coalesced second pass from ReloadSchedule.
        if (_flight != null && Group is TvReadGroup.Programs or TvReadGroup.Lineup) _flight.Invalidated = true;
    }

    internal override void CancelLocked(List<CancellationTokenSource> cancelled)
    {
        if (_flight == null) return;
        cancelled.Add(_flight.Cancellation);
        // Its end is not waited for: whoever asks next starts a read of its own.
        _flight.Done.TrySetResult();
        _flight = null;
        _state = _state with { IsFetching = false };
    }

    private bool StaleLocked => _state.Data == null || _state.IsInvalidated || Owner.Time.GetUtcNow() - _state.AnsweredAt >= Options.StaleAfter;

    // The same news keeps the same object, so a view that compares references leaves alone what did not change.
    private T MergedLocked(T data)
    {
        data = Owner.ApplyFavoritesLocked(data);
        return _state.Data is not { } held ? data
            : EqualityComparer<T>.Default.Equals(held, data) ? held
            : _merge?.Invoke(held, data) ?? data;
    }

    /// <summary>Null when one is on its way already.</summary>
    private Flight? BeginLocked(TaskCompletionSource? completion = null)
    {
        if (_flight != null) return null;
        _flight = new(completion);
        // With nothing held, asking again is waiting again, not failed.
        _state = _state.Data == null ? _state with { Error = null, IsFetching = true } : _state with { IsFetching = true };
        return _flight;
    }

    private void Run(Flight flight)
    {
        Raise();
        _ = RunAsync(flight);
    }

    private async Task RunAsync(Flight flight)
    {
        var ct = flight.Cancellation.Token;
        T? answer = null;
        Exception? failure = null;
        try
        {
            for (var failures = 0; answer == null; failures++)
            {
                try { answer = await _read(ct).ConfigureAwait(false) ?? throw new InvalidDataException("Empty API response."); }
                catch (Exception error) when (Options.Retry && failures < 2 && !ct.IsCancellationRequested && Api.TvProblems.IsTransient(error))
                {
                    await Task.Delay(RetryDelay(error, failures), Owner.Time, ct).ConfigureAwait(false);
                }
            }
        }
        catch (Exception error) { failure = error; }

        Flight? follow = null;
        lock (Owner.Gate)
        {
            // Left, retired or replaced meanwhile: its answer is let go.
            if (!ReferenceEquals(_flight, flight)) return;
            _flight = null;
            var now = Owner.Time.GetUtcNow();
            if (failure == null && _state.Data == null) Owner.MakeRoomLocked(this);
            _state = failure switch
            {
                null => new(MergedLocked(answer!), now, null, default, false, flight.Invalidated),
                // Given up rather than failed (the viewer or the request context changed): asked again when it is next wanted.
                OperationCanceledException when !Api.TvProblems.IsTransient(failure) => _state with { IsFetching = false, IsInvalidated = true },
                _ => _state with { Error = failure, FailedAt = now, IsFetching = false },
            };
            // Keep joiners waiting for the post-change answer, even if several events arrived.
            if (flight.Invalidated && Watchers > 0 && Owner.WindowShown) follow = BeginLocked(flight.Done);
        }
        flight.Cancellation.Dispose();
        if (follow != null) { Run(follow); return; }
        flight.Done.TrySetResult();
        Raise();
    }

    internal static TimeSpan RetryDelay(Exception error, int failures)
    {
        var wait = TimeSpan.FromSeconds(1 << failures);
        var asked = error is Api.ApiException { RetryAfterSeconds: > 0 and { } seconds } ? TimeSpan.FromSeconds(Math.Min(seconds, 30)) : default;
        return asked > wait ? asked : wait;
    }

    internal void Leave(Action? changed, bool finish)
    {
        var cancelled = new List<CancellationTokenSource>();
        lock (Owner.Gate)
        {
            if (changed != null) Changed -= changed;
            Watchers--;
            if (Watchers == 0)
            {
                LeftAt = Owner.Time.GetUtcNow();
                if (!finish) CancelLocked(cancelled);
            }
        }
        TvReadCoordinator.Cancel(cancelled);
    }

    /// <summary>One view's interest in an answer.</summary>
    public sealed class TvWatch(TvRead<T> read, Action? changed) : IDisposable
    {
        private int _left;

        public TvRead<T> Read { get; } = read;

        /// <summary>Stops watching. A read nobody else watches is stopped.</summary>
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _left, 1) == 0) Read.Leave(changed, finish: false);
        }

        /// <summary>Stops watching, and lets a read on its way finish for the way back.</summary>
        public void Leave()
        {
            if (Interlocked.Exchange(ref _left, 1) == 0) Read.Leave(changed, finish: true);
        }
    }
}
