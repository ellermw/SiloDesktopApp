using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Admin;

namespace SiloPlayer.Core.Services.Admin;

/// <summary>
/// The lists that the Sources pages, the sidebar's mark and the Dashboard's notice share: one read on its way for each, one answer for all, and read
/// again while someone follows it. They belong to the administrator who is signed in and are gone when that changes. Any thread may use it, and its
/// events come on any thread.
/// </summary>
public sealed class AdminTvSourcesStore : IDisposable
{
    public static readonly TimeSpan ListEvery = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan RetryEvery = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan ListFresh = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan SettingsFresh = TimeSpan.FromSeconds(30);

    public AdminTvSourcesStore(AdminTvSourcesApi api, AdminMonitorAuthority authority, TimeProvider? time = null)
    {
        time ??= TimeProvider.System;
        Settings = new(authority, time, SettingsFresh, api.SettingsAsync);
        Sources = new(authority, time, ListFresh, api.SourcesAsync);
        Guides = new(authority, time, ListFresh, api.GuideSourcesAsync);
        Streams = new(authority, time, TimeSpan.Zero, api.StreamsAsync);
    }

    public AdminTvSourcesRead<AdminTvSourcesSettings> Settings { get; }
    public AdminTvSourcesRead<IReadOnlyList<AdminTvSourceRecord>> Sources { get; }
    public AdminTvSourcesRead<IReadOnlyList<AdminTvGuideSourceRecord>> Guides { get; }
    public AdminTvSourcesRead<AdminTvSourcesStreams> Streams { get; }

    /// <summary>Whether live channels are on: the feature and its live part. Null until the settings are read.</summary>
    public bool? LiveOn => Settings.Value?.IsLiveOn;

    /// <summary>
    /// Follows the settings. Retry once a minute while live channels are off or a read failed, even if the last good answer said they were on.
    /// A server without them is not asked again.
    /// </summary>
    public AdminTvSourcesFollow FollowSettings(bool paused = false) => Settings.Follow(read => read.IsMissing || read is { Error: null, Value.IsLiveOn: true } ? null : RetryEvery, paused);

    // A page left during a PUT lives until it finishes. A new page under the same authority shares its guard.
    private readonly HashSet<(long Epoch, string ChannelId)> _delays = [];
    internal event Action<MonitorAuthorityLease, (string ChannelId, long? Seconds)?>? DelayChanged;

    internal bool SavingDelay(MonitorAuthorityLease owner, string channelId)
    {
        lock (_delays) return _delays.Contains((owner.Epoch, channelId));
    }

    internal bool TryBeginDelay(MonitorAuthorityLease owner, string channelId)
    {
        lock (_delays)
            if (!_delays.Add((owner.Epoch, channelId))) return false;
        DelayChanged?.Invoke(owner, null);
        return true;
    }

    internal void AcknowledgeDelay(MonitorAuthorityLease owner, string channelId, long? seconds) => DelayChanged?.Invoke(owner, (channelId, seconds));

    internal void EndDelay(MonitorAuthorityLease owner, string channelId)
    {
        lock (_delays) _delays.Remove((owner.Epoch, channelId));
        // Verification may finish after another page has read a newer value. Only release the guard here.
        DelayChanged?.Invoke(owner, null);
    }

    /// <summary>A write changed the sources: what is shown is read again, and what is not is read when it is.</summary>
    /// <param name="settings">The settings count accounts and channels, so they move too.</param>
    public void Invalidate(bool settings = true)
    {
        if (settings) Settings.Invalidate();
        Sources.Invalidate();
        Guides.Invalidate();
        Streams.Invalidate();
    }

    public void Dispose()
    {
        DelayChanged = null;
        Settings.Dispose();
        Sources.Dispose();
        Guides.Dispose();
        Streams.Dispose();
    }
}

/// <summary>Someone who shows what a read answers. While it is paused, or once it is disposed, it asks for no new read.</summary>
public abstract class AdminTvSourcesFollow : IDisposable
{
    public abstract bool Paused { get; set; }
    public abstract void Dispose();
}

/// <summary>One shared read (see <see cref="AdminTvSourcesStore"/>): its last answer, its failure, and when it is asked again by itself.</summary>
public sealed class AdminTvSourcesRead<T> : IDisposable where T : class
{
    private sealed class Run(CancellationTokenSource stop, long epoch)
    {
        public CancellationTokenSource Stop { get; } = stop;
        public long Epoch { get; } = epoch;
        public Task Task { get; set; } = Task.CompletedTask;
    }

    private sealed class Follower(AdminTvSourcesRead<T> read, Func<AdminTvSourcesRead<T>, TimeSpan?> every, bool paused) : AdminTvSourcesFollow
    {
        public bool Asleep = paused;
        public TimeSpan? Every => Asleep ? null : every(read);
        public override bool Paused { get => Asleep; set => read.Pause(this, value); }
        public override void Dispose() => read.Leave(this);
    }

    private readonly AdminMonitorAuthority _authority;
    private readonly TimeProvider _time;
    private readonly TimeSpan _fresh;
    private readonly Func<MonitorAuthorityLease, CancellationToken, Task<T>> _read;
    private readonly object _gate = new();
    private readonly List<Follower> _followers = [];
    private Run? _run;
    private CancellationTokenSource? _wait;
    private long _epoch;
    private T? _value;
    private Exception? _error;
    private DateTimeOffset? _readAt;
    private bool _stale;
    private long _answers;
    private bool _disposed;

    internal AdminTvSourcesRead(AdminMonitorAuthority authority, TimeProvider time, TimeSpan fresh, Func<MonitorAuthorityLease, CancellationToken, Task<T>> read)
    {
        _authority = authority;
        _time = time;
        _fresh = fresh;
        _read = read;
        _epoch = authority.Epoch;
        authority.AvailabilityChanged += OnAuthorityChanged;
    }

    /// <summary>An answer came, or everything read is gone. On any thread.</summary>
    public event Action? Changed;

    /// <summary>The last answer. A read that fails keeps the one before it.</summary>
    public T? Value { get { lock (_gate) return IsMine() ? _value : null; } }
    /// <summary>Why the last read failed, or null.</summary>
    public Exception? Error { get { lock (_gate) return IsMine() ? _error : null; } }
    /// <summary>How many reads have ended, one way or the other.</summary>
    public long Answers { get { lock (_gate) return IsMine() ? _answers : 0; } }
    public bool Answered => Answers > 0;
    public bool IsReading { get { lock (_gate) return _run != null; } }
    /// <summary>The server's build does not have it: it is not asked again by itself.</summary>
    public bool IsMissing => Error is ApiException { StatusCode: 404 or 405 or 501 };
    public bool IsNotInBuild => Error is ApiException { StatusCode: 501 };

    private bool IsMine() => _epoch == _authority.Epoch && _authority.IsAvailable;

    /// <summary>Shows what it answers from now on. It is read at once unless it was read just now, or is being read.</summary>
    /// <param name="every">How long after an answer it is read again; null for not by itself.</param>
    public AdminTvSourcesFollow Follow(Func<AdminTvSourcesRead<T>, TimeSpan?> every, bool paused = false)
    {
        var follower = new Follower(this, every, paused);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _followers.Add(follower);
            if (_run == null && IsStale()) StartLocked();
            else ScheduleLocked();
        }
        return follower;
    }

    private bool IsStale() => _stale || _readAt is not { } at || _error != null || _time.GetUtcNow() - at >= _fresh;

    private void Leave(Follower follower)
    {
        lock (_gate)
        {
            if (!_followers.Remove(follower)) return;
            ScheduleLocked();
        }
    }

    private void Pause(Follower follower, bool paused)
    {
        lock (_gate)
        {
            if (follower.Asleep == paused) return;
            follower.Asleep = paused;
            if (_followers.Contains(follower)) ScheduleLocked();
        }
    }

    /// <summary>Reads it now, or joins the read on its way. The task ends with the answer, whatever it is.</summary>
    public Task ReadAsync() => ReadAsync(again: false);

    /// <summary>Something changed it: what was read is no longer current. It is read again at once while it is followed, from the start.</summary>
    public void Invalidate()
    {
        lock (_gate)
        {
            _stale = true;
            if (_followers.Count == 0) return;
        }
        _ = ReadAsync(again: true);
    }

    /// <summary>Reads it from the start: an answer on its way may be from before what is asked about.</summary>
    public Task ReadAgainAsync() => ReadAsync(again: true);

    private Task ReadAsync(bool again)
    {
        lock (_gate)
        {
            if (_disposed) return Task.CompletedTask;
            if (_run is { } running && !again) return running.Task;
            return StartLocked();
        }
    }

    private Task StartLocked()
    {
        Stop(ref _wait);
        var before = _run;
        _run = null;
        if (IsMine())
        {
            var run = _run = new Run(new CancellationTokenSource(), _epoch);
            run.Task = RunAsync(run);
        }
        Stop(before);
        return _run?.Task ?? Task.CompletedTask;
    }

    // Not on this thread: what waits for the read would go on inside the lock.
    private static void Stop(Run? run) => _ = run?.Stop.CancelAsync();

    private async Task RunAsync(Run run)
    {
        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        T? value = null;
        Exception? error = null;
        try
        {
            using var lease = _authority.Capture(run.Stop.Token);
            if (lease.Epoch != run.Epoch) throw new MonitorAuthorityRetiredException();
            value = await _read(lease, lease.Token).ConfigureAwait(false);
            lease.ThrowIfRetired();
        }
        catch (Exception failure) { error = failure; }
        Task? next = null;
        lock (_gate)
        {
            // Another read took its place: whoever waits for this one waits for that.
            if (!ReferenceEquals(_run, run)) next = _run?.Task;
            else
            {
                _run = null;
                // The administrator went away in between: nothing was answered.
                if (error is not MonitorAuthorityRetiredException)
                {
                    _readAt = _time.GetUtcNow();
                    _answers++;
                    _error = error;
                    if (error == null) (_value, _stale) = (value, false);
                    ScheduleLocked();
                }
            }
        }
        if (next != null) await next.ConfigureAwait(false);
        else Changed?.Invoke();
    }

    /// <summary>Waits for the time it is read again by itself, if anyone who shows it asks for that.</summary>
    private void ScheduleLocked()
    {
        Stop(ref _wait);
        if (_disposed || _run != null || !IsMine()) return;
        TimeSpan? every = null;
        foreach (var follower in _followers)
            if (follower.Every is { } wanted && (every == null || wanted < every)) every = wanted;
        if (every is not { } after) return;
        var due = _readAt is { } at ? at + after - _time.GetUtcNow() : TimeSpan.Zero;
        if (due > TimeSpan.Zero) _ = WaitAsync(due, _wait = new CancellationTokenSource());
        else StartLocked();
    }

    private async Task WaitAsync(TimeSpan due, CancellationTokenSource wait)
    {
        try { await Task.Delay(due, _time, wait.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) { return; }
        lock (_gate)
        {
            if (!ReferenceEquals(_wait, wait) || _disposed) return;
            _wait = null;
            if (_run == null) StartLocked();
        }
    }

    private void OnAuthorityChanged()
    {
        lock (_gate)
        {
            if (_disposed) return;
            var epoch = _authority.Epoch;
            if (epoch != _epoch)
            {
                _epoch = epoch;
                Stop(_run);
                _run = null;
                Stop(ref _wait);
                (_value, _error, _readAt, _stale, _answers) = (null, null, null, false, 0);
            }
            if (_run == null)
                if (_followers.Count > 0 && _readAt == null) StartLocked();
                else ScheduleLocked();
        }
        Changed?.Invoke();
    }

    private static void Stop(ref CancellationTokenSource? source)
    {
        source?.Cancel();
        source = null;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _followers.Clear();
            Stop(_run);
            _run = null;
            Stop(ref _wait);
            Changed = null;
        }
        _authority.AvailabilityChanged -= OnAuthorityChanged;
    }
}
