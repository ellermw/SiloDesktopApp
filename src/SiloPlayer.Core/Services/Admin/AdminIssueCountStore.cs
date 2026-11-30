using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Admin;

namespace SiloPlayer.Core.Services.Admin;

/// <summary>Shares issue counts under the current admin authority and polls while the sidebar listens.</summary>
public sealed class AdminIssueCountStore : IAdminNavBadgeSource, IDisposable
{
    private static readonly TimeSpan StaleAfter = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(60);

    private readonly AdminIssuesApi _api;
    private readonly AdminMonitorAuthority _authority;
    private readonly TimeProvider _time;
    private readonly object _gate = new();
    private Action? _changed;
    private CancellationTokenSource? _poll;
    private Task<AdminIssueCounts>? _read;
    private AdminIssueCounts? _counts;
    private DateTimeOffset _readAt;
    private long _epoch;
    private AdminIssueCounts? _announcedCounts;
    private bool _pollBlocked;
    private bool _disposed;

    public AdminIssueCountStore(AdminIssuesApi api, AdminMonitorAuthority authority, TimeProvider? time = null)
    {
        _api = api;
        _authority = authority;
        _time = time ?? TimeProvider.System;
        _epoch = authority.Epoch;
        _authority.AvailabilityChanged += OnAuthorityChanged;
    }

    /// <summary>The current positive open count and the spoken suffix appended to the Issues label.</summary>
    public AdminNavBadge? Current
    {
        get
        {
            lock (_gate)
            {
                var open = OpenCountLocked();
                return open == 0 ? null : new(AdminNavBadgeKind.Count, open,
                    AdminIssuesText.T("web.admin.issues.nav.openBadge", AdminText.Count(open)));
            }
        }
    }

    public AdminRoute Route => AdminRoute.IssueQueue;
    public AdminIssueCounts? Snapshot
    {
        get { lock (_gate) return CurrentCountsLocked(); }
    }

    public event Action? Changed
    {
        add
        {
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (value == null) return;
                if (_changed == null)
                {
                    _pollBlocked = false;
                    StartPollLocked();
                }
                _changed += value;
            }
        }
        remove
        {
            CancellationTokenSource? stop = null;
            lock (_gate)
            {
                _changed -= value;
                if (_changed == null)
                {
                    stop = _poll;
                    _poll = null;
                }
            }
            StopPoll(stop);
        }
    }

    public async Task<AdminIssueCounts> GetAsync(MonitorAuthorityLease caller, bool force = false)
    {
        caller.ThrowIfRetired();
        Task<AdminIssueCounts> read;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!ReferenceEquals(caller.Owner, _authority) || caller.Epoch != _epoch)
                throw new MonitorAuthorityRetiredException();
            if (!force && _counts != null && _time.GetUtcNow() - _readAt < StaleAfter) return _counts;
            read = _read ??= ReadAsync(caller.Epoch);
        }
        var result = await read.WaitAsync(caller.Token).ConfigureAwait(false);
        caller.ThrowIfRetired();
        return result;
    }

    /// <summary>Reads after an accepted settings write, including when an earlier count read was in flight.</summary>
    internal async Task RefreshAfterWriteAsync(MonitorAuthorityLease caller)
    {
        Task<AdminIssueCounts>? previous;
        lock (_gate) previous = _read;
        if (previous != null)
        {
            try { await previous.WaitAsync(caller.Token).ConfigureAwait(false); }
            catch (Exception) when (caller.IsCurrent) { } // A pre-write refusal does not decide the new read.
        }
        await GetAsync(caller, force: true).ConfigureAwait(false);
    }

    private async Task<AdminIssueCounts> ReadAsync(long epoch)
    {
        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        try
        {
            using var lease = _authority.Capture();
            if (lease.Epoch != epoch) throw new MonitorAuthorityRetiredException();
            var counts = await _api.GetCountsAsync(lease).ConfigureAwait(false);
            lock (_gate)
            {
                lease.ThrowIfRetired();
                if (_disposed || _epoch != epoch) throw new MonitorAuthorityRetiredException();
                _counts = counts;
                _readAt = _time.GetUtcNow();
            }
            return counts;
        }
        catch (ApiException error) when (error.StatusCode is 403 or 404)
        {
            lock (_gate)
                if (_epoch == epoch)
                {
                    _counts = null;
                    _pollBlocked = true;
                }
            throw;
        }
        finally
        {
            lock (_gate)
                if (_epoch == epoch) _read = null;
            RaiseIfCountsChanged();
        }
    }

    private void StartPollLocked()
    {
        _poll = new();
        _ = PollAsync(_poll.Token);
    }

    private async Task PollAsync(CancellationToken ct)
    {
        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        while (!ct.IsCancellationRequested)
        {
            lock (_gate)
                if (_pollBlocked) return;
            try
            {
                if (_authority.IsAvailable)
                {
                    using var lease = _authority.Capture(ct);
                    await GetAsync(lease).ConfigureAwait(false);
                }
            }
            catch (ApiException error) when (error.StatusCode is 403 or 404) { return; }
            catch (Exception) { if (ct.IsCancellationRequested) return; }
            try { await Task.Delay(PollInterval, _time, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
        }
    }

    private void OnAuthorityChanged()
    {
        CancellationTokenSource? stop;
        lock (_gate)
        {
            if (_disposed) return;
            var epoch = _authority.Epoch;
            if (_epoch == epoch) return;
            _epoch = epoch;
            _counts = null;
            _read = null;
            _pollBlocked = false;
            stop = _poll;
            _poll = null;
            if (_changed != null) StartPollLocked();
        }
        StopPoll(stop);
        RaiseIfCountsChanged();
    }

    private AdminIssueCounts? CurrentCountsLocked() => !_authority.IsAvailable || _authority.Epoch != _epoch ? null : _counts;
    private long OpenCountLocked() => CurrentCountsLocked()?.Open ?? 0;

    private void RaiseIfCountsChanged()
    {
        Action? handler;
        lock (_gate)
        {
            var counts = CurrentCountsLocked();
            if (_announcedCounts == counts) return;
            _announcedCounts = counts;
            handler = _changed;
        }
        handler?.Invoke();
    }

    private static void StopPoll(CancellationTokenSource? poll)
    {
        poll?.Cancel();
        poll?.Dispose();
    }

    public void Dispose()
    {
        CancellationTokenSource? stop;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            stop = _poll;
            _poll = null;
            _changed = null;
            _counts = null;
        }
        _authority.AvailabilityChanged -= OnAuthorityChanged;
        StopPoll(stop);
    }
}
