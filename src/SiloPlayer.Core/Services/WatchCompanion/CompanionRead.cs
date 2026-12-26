using SiloPlayer.Core.Api;

namespace SiloPlayer.Core.Services.WatchCompanion;

/// <summary>
/// One companion document the player reads: its last answer, whether the last try failed, and its polling. It is read when it is
/// first needed, again every three seconds while the server is still writing and something on screen waits for it, and never by two
/// requests at once. The answer before a failed read stays, and so does the answer while a newer one is on its way.
/// Every member is used under the store's lock.
/// </summary>
internal sealed class CompanionRead<T>(CompanionStore store, TimeProvider clock, string key, Func<CancellationToken, Task<T>> fetch,
    Func<T, bool>? preparing = null, int retries = 2) where T : class
{
    /// <summary>How often a read waits before asking again while the server builds the subtitles or a recap.</summary>
    public static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(3);
    /// <summary>An answer this old is read again when its tab opens.</summary>
    public static readonly TimeSpan FreshFor = TimeSpan.FromMinutes(2);

    private CancellationTokenSource? _request;
    private TaskCompletionSource? _settled;
    private ITimer? _poll;
    private DateTimeOffset _readAt;
    private Exception? _error;
    private bool _invalidated;

    public string Key { get; } = key;
    public T? Data { get; private set; }
    /// <summary>The place of <see cref="Data"/> in the order of things that happened; see <see cref="CompanionOrder"/>.</summary>
    public long DataOrder { get; private set; }
    /// <summary>The last try failed. An answer from before it can still be in <see cref="Data"/>.</summary>
    public bool Failed => _error != null;
    public bool TransientFailure => _error != null && WatchCompanionErrors.IsTransient(_error);
    public bool Fetching => _request != null;
    public bool Retired { get; private set; }

    private bool Preparing => Data is { } data && preparing?.Invoke(data) == true;

    /// <summary>Revalidate on the next active drive without dropping the last answer.</summary>
    public void Invalidate() => _invalidated = true;

    /// <summary>Poll while the document is preparing or we still need a read after an accepted request.</summary>
    public void Drive(bool active, bool poll, bool pendingRead = false)
    {
        if (Retired) return;
        if (active && (_invalidated || (Data == null && !Failed && !Fetching))) Start();
        // A refusal that will not pass (the title is gone, or may no longer be played) ends the wait.
        if (active && poll && !Fetching && (Preparing || pendingRead) && (!Failed || TransientFailure))
        {
            if (_poll != null) return;
            ITimer? timer = null;
            timer = clock.CreateTimer(_ => store.Mutate(() =>
            {
                if (_poll == null || !ReferenceEquals(_poll, timer)) return;
                StopPoll();
                Start();
            }), null, PollInterval, Timeout.InfiniteTimeSpan);
            _poll = timer;
        }
        else StopPoll();
    }

    /// <summary>The part that shows it opened: read again an answer that is old, failed or was still being written.</summary>
    public void Refresh()
    {
        if (Retired || Fetching) return;
        var age = clock.GetUtcNow() - _readAt;
        if (Data == null || Failed || age >= FreshFor || (Preparing && age >= PollInterval)) Start();
    }

    /// <summary>Reads now in place of any read under way. The task ends when this read, or one that replaced it, is settled.</summary>
    public Task Start()
    {
        if (Retired) return Task.CompletedTask;
        _invalidated = false;
        StopPoll();
        store.Cancel(_request);
        Settled();
        // The first read shows as loading again, not as failed.
        if (Data == null) _error = null;
        var request = _request = new CancellationTokenSource();
        var settled = _settled = new TaskCompletionSource();
        store.Defer(() => _ = FetchAsync(request));
        return settled.Task;
    }

    /// <summary>Drops the answer: it may quote what the viewer may no longer see.</summary>
    public void Clear()
    {
        Stop();
        Data = null;
        _error = null;
    }

    public void Retire()
    {
        Stop();
        Retired = true;
    }

    private void Stop()
    {
        StopPoll();
        store.Cancel(_request);
        _request = null;
        Settled();
    }

    private void StopPoll()
    {
        _poll?.Dispose();
        _poll = null;
    }

    private void Settled()
    {
        if (_settled is { } settled) store.Defer(() => settled.TrySetResult());
        _settled = null;
    }

    private async Task FetchAsync(CancellationTokenSource request)
    {
        T? value = null;
        Exception? error = null;
        for (var failures = 0; ; failures++)
        {
            try
            {
                value = await fetch(request.Token).ConfigureAwait(false);
                break;
            }
            catch (Exception ex)
            {
                if (request.IsCancellationRequested) return;
                error = ex;
            }
            if (failures >= retries || !WatchCompanionErrors.IsTransient(error)) break;
            try { await Task.Delay(WatchCompanionErrors.RetryDelay(error, failures), clock, request.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
        }
        store.Mutate(() =>
        {
            // A read that was replaced or dropped takes no late reply.
            if (!ReferenceEquals(_request, request)) return;
            _request = null;
            _error = value == null ? error ?? new InvalidDataException("Empty Watch Companion response.") : null;
            if (value != null)
            {
                Data = value;
                DataOrder = CompanionOrder.Next();
                _readAt = clock.GetUtcNow();
            }
            Settled();
        });
    }
}

/// <summary>
/// Orders answers and accepted requests without a clock: an answer read before a request was accepted says nothing about what the
/// request started.
/// </summary>
internal static class CompanionOrder
{
    private static long _last;
    public static long Next() => Interlocked.Increment(ref _last);
}
