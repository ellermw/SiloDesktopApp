namespace SiloPlayer.Core.Services.DirectConnections;

/// <summary>
/// The app events that read the direct-connections capability again (client contract rule 1): the main window coming to the
/// foreground (at most once per <see cref="ForegroundInterval"/>), waking from sleep (at once) and a network change (debounced by
/// <see cref="NetworkDebounce"/>, so a burst of change notifications is one refetch). The app has no capability invalidation event
/// to forward. Every trigger only posts to the service's loop; none blocks its caller.
/// </summary>
public sealed class DirectConnectionRefetchTriggers : IDisposable
{
    public static readonly TimeSpan ForegroundInterval = TimeSpan.FromMinutes(1);
    public static readonly TimeSpan NetworkDebounce = TimeSpan.FromSeconds(3);

    private readonly Action _refetch;
    private readonly TimeProvider _time;
    private readonly object _gate = new();
    private DateTimeOffset? _lastForeground;
    private ITimer? _networkTimer;
    private bool _disposed;

    public DirectConnectionRefetchTriggers(Action refetch, TimeProvider? time = null)
    {
        _refetch = refetch ?? throw new ArgumentNullException(nameof(refetch));
        _time = time ?? TimeProvider.System;
    }

    public DirectConnectionRefetchTriggers(DirectConnectionService service, TimeProvider? time = null)
        : this(service.Refetch, time) { }

    /// <summary>The main window was activated.</summary>
    public void OnForeground()
    {
        lock (_gate)
        {
            if (_disposed) return;
            var now = _time.GetUtcNow();
            if (_lastForeground is { } last && now - last < ForegroundInterval) return;
            _lastForeground = now;
        }
        Fire();
    }

    /// <summary>The system resumed from sleep.</summary>
    public void OnResume()
    {
        lock (_gate) if (_disposed) return;
        Fire();
    }

    /// <summary>The network changed; the refetch waits until no change arrived for <see cref="NetworkDebounce"/>.</summary>
    public void OnNetworkChanged()
    {
        lock (_gate)
        {
            if (_disposed) return;
            if (_networkTimer == null) _networkTimer = _time.CreateTimer(_ => OnNetworkSettled(), null, NetworkDebounce, Timeout.InfiniteTimeSpan);
            else _networkTimer.Change(NetworkDebounce, Timeout.InfiniteTimeSpan);
        }
    }

    private void OnNetworkSettled()
    {
        lock (_gate) if (_disposed) return;
        Fire();
    }

    private void Fire()
    {
        try { _refetch(); } catch { /* The service posts to its loop; a stopped service has nothing to refetch. */ }
    }

    public void Dispose()
    {
        ITimer? timer;
        lock (_gate)
        {
            _disposed = true;
            timer = _networkTimer;
            _networkTimer = null;
        }
        timer?.Dispose();
    }
}
