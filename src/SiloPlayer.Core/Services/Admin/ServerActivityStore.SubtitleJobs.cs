using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Admin;

namespace SiloPlayer.Core.Services.Admin;

public sealed record AdminSubtitleJobsSnapshot(
    long Grant, bool Available, bool Loading, bool HasError, AdminSubtitleJobPage? FirstPage,
    IReadOnlyList<string> PendingCancellations, long QueueRevision)
{
    public static readonly AdminSubtitleJobsSnapshot Empty = new(0, false, false, false, null, [], 0);
}

public enum AdminSubtitleCancelResult { Retired, Acknowledged, Failed }

public sealed partial class ServerActivityStore
{
    private static readonly TimeSpan ActiveSubtitlePoll = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan IdleSubtitlePoll = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan SubtitleCapabilityLifetime = TimeSpan.FromMinutes(5);
    private AdminSubtitleJobsSnapshot _subtitleJobs = AdminSubtitleJobsSnapshot.Empty;
    private DateTimeOffset _subtitleCapabilityDue;
    private DateTimeOffset _subtitleQueueDue;
    private Task? _subtitleRead;
    private long _subtitleReadVersion;
    private IDisposable? _subtitlePoll;
    private bool _subtitleJobsVisible = true;
    private bool _subtitleCapabilityFailed;

    public Task RefreshSubtitleJobsAsync() => StartSubtitleJobsRead(forceCapability: true);

    public void SetSubtitleJobsVisible(bool visible)
    {
        lock (_gate)
        {
            if (_subtitleJobsVisible == visible) return;
            _subtitleJobsVisible = visible;
            if (!visible) StopSubtitleJobsPollNoLock();
        }
        if (visible) _ = StartSubtitleJobsRead(forceCapability: false);
    }

    private void StopSubtitleJobsPollNoLock()
    {
        _subtitlePoll?.Dispose();
        _subtitlePoll = null;
    }

    private void ResetSubtitleJobsNoLock()
    {
        StopSubtitleJobsPollNoLock();
        _subtitleReadVersion++;
        _subtitleRead = null;
        _subtitleCapabilityDue = _subtitleQueueDue = default;
        _subtitleCapabilityFailed = false;
        _subtitleJobs = AdminSubtitleJobsSnapshot.Empty with { Grant = _subtitleJobs.Grant + 1 };
    }

    private Task StartSubtitleJobsRead(bool forceCapability)
    {
        lock (_gate)
        {
            if (_disposed || _demand == 0 || !_subtitleJobsVisible || _lease is not { IsCurrent: true } lease) return Task.CompletedTask;
            if (_subtitleRead is { IsCompleted: false } running) return running;
            StopSubtitleJobsPollNoLock();
            var now = _scheduler.UtcNow;
            var checkCapability = forceCapability || now >= _subtitleCapabilityDue;
            if (!checkCapability && (!_subtitleJobs.Available || now < _subtitleQueueDue))
            {
                ArmSubtitlePollNoLock(lease, now);
                return Task.CompletedTask;
            }
            var loading = _subtitleJobs.FirstPage == null && !_subtitleJobs.Loading;
            if (loading) _subtitleJobs = _subtitleJobs with { Loading = true };
            return _subtitleRead = ReadSubtitleJobsAsync(lease, ++_subtitleReadVersion, checkCapability, loading);
        }
    }

    private async Task ReadSubtitleJobsAsync(MonitorAuthorityLease lease, long version, bool checkCapability, bool loading)
    {
        await Task.Yield();
        if (!ApplySubtitleRead(lease, version, static () => { }, publish: loading)) return;
        try
        {
            if (checkCapability && !await ReadSubtitleCapabilityAsync(lease, version).ConfigureAwait(false)) return;
            var page = await _api.ListSubtitleJobsAsync(lease).ConfigureAwait(false);
            ApplySubtitleRead(lease, version, () =>
            {
                var previous = _subtitleJobs.FirstPage;
                if (_subtitleJobs.HasError != _subtitleCapabilityFailed || previous == null ||
                    previous.Total != page.Total || previous.Page.NextCursor != page.Page.NextCursor ||
                    !previous.Items.SequenceEqual(page.Items))
                    _subtitleJobs = _subtitleJobs with { FirstPage = page, HasError = _subtitleCapabilityFailed };
            });
        }
        catch (OperationCanceledException) when (!lease.IsCurrent) { }
        catch (Exception error)
        {
            ApplySubtitleRead(lease, version, () =>
            {
                if (IsSubtitleAccessDenied(error))
                {
                    RevokeSubtitleGrantNoLock(error: true);
                    _subtitleCapabilityDue = _scheduler.UtcNow + IdleSubtitlePoll;
                }
                else
                {
                    _subtitleJobs = _subtitleJobs with { HasError = true };
                }
            });
        }
        finally
        {
            ApplySubtitleRead(lease, version, () =>
            {
                _subtitleRead = null;
                if (_subtitleJobs.Loading) _subtitleJobs = _subtitleJobs with { Loading = false };
                var now = _scheduler.UtcNow;
                _subtitleQueueDue = now + (_subtitleJobs.FirstPage?.Items.Count > 0 ? ActiveSubtitlePoll : IdleSubtitlePoll);
                ArmSubtitlePollNoLock(lease, now);
            });
        }
    }

    private async Task<bool> ReadSubtitleCapabilityAsync(MonitorAuthorityLease lease, long version)
    {
        try
        {
            var capability = await _api.GetSubtitleJobCapabilityAsync(lease).ConfigureAwait(false);
            return ApplySubtitleRead(lease, version, () =>
            {
                _subtitleCapabilityDue = _scheduler.UtcNow + SubtitleCapabilityLifetime;
                _subtitleCapabilityFailed = false;
                if (!capability.CanMonitor) RevokeSubtitleGrantNoLock(error: false);
                else if (!_subtitleJobs.Available || _subtitleJobs.HasError)
                    _subtitleJobs = _subtitleJobs with { Available = true, HasError = false };
            }) && capability.CanMonitor;
        }
        catch (OperationCanceledException) when (!lease.IsCurrent) { return false; }
        catch (Exception error)
        {
            var available = false;
            ApplySubtitleRead(lease, version, () =>
            {
                var unsupported = error is ApiException { StatusCode: 404 or 405 or 501 };
                _subtitleCapabilityFailed = !unsupported;
                _subtitleCapabilityDue = _scheduler.UtcNow + (unsupported ? SubtitleCapabilityLifetime : IdleSubtitlePoll);
                if (IsTransientSubtitleRead(error))
                {
                    _subtitleJobs = _subtitleJobs with { HasError = true };
                    available = _subtitleJobs.Available;
                }
                else RevokeSubtitleGrantNoLock(error: !unsupported);
            });
            return available;
        }
    }

    private void ArmSubtitlePollNoLock(MonitorAuthorityLease lease, DateTimeOffset now)
    {
        if (_demand == 0 || !_subtitleJobsVisible) return;
        StopSubtitleJobsPollNoLock();
        var due = !_subtitleJobs.Available || _subtitleCapabilityDue < _subtitleQueueDue ? _subtitleCapabilityDue : _subtitleQueueDue;
        _subtitlePoll = _scheduler.Schedule(due - now, () =>
        {
            lock (_gate)
                if (!ReferenceEquals(_lease, lease)) return;
            _ = StartSubtitleJobsRead(forceCapability: false);
        });
    }

    private bool ApplySubtitleRead(MonitorAuthorityLease lease, long version, Action update, bool publish = false)
    {
        lock (_gate)
        {
            if (_disposed || !ReferenceEquals(_lease, lease) || !lease.IsCurrent || version != _subtitleReadVersion) return false;
            var previous = _subtitleJobs;
            update();
            publish |= !ReferenceEquals(previous, _subtitleJobs);
            if (publish) _version++;
        }
        if (publish) Publish();
        return true;
    }

    private void RevokeSubtitleGrantNoLock(bool error)
    {
        if (_subtitleJobs.Available) _subtitleJobs = _subtitleJobs with { Grant = _subtitleJobs.Grant + 1 };
        _subtitleJobs = _subtitleJobs with { Available = false, HasError = error, FirstPage = null, PendingCancellations = [] };
    }

    private static bool IsSubtitleAccessDenied(Exception error) => error is ApiException { StatusCode: 401 or 403 };

    private static bool IsTransientSubtitleRead(Exception error) =>
        error is HttpRequestException or OperationCanceledException or ApiException { StatusCode: 408 or 429 or 500 or 502 or 503 or 504 };

    private bool IsSubtitleGrantCurrentNoLock(long grant) =>
        !_disposed && _lease?.IsCurrent == true && _subtitleJobs.Available && _subtitleJobs.Grant == grant;

    public Task<AdminSubtitleJobPage> ReadSubtitleJobsPageAsync(long grant, string cursor, CancellationToken ct) =>
        ReadSubtitleJobDetailAsync(grant, lease => _api.ListSubtitleJobsAsync(lease, cursor, ct), ct);

    public Task<AdminSubtitleJobHistory> ReadSubtitleJobsHistoryAsync(long grant, AdminSubtitleJobPeriod period, CancellationToken ct) =>
        ReadSubtitleJobDetailAsync(grant, lease => _api.GetSubtitleJobHistoryAsync(lease, period, ct), ct);

    private async Task<T> ReadSubtitleJobDetailAsync<T>(long grant, Func<MonitorAuthorityLease, Task<T>> read, CancellationToken ct)
    {
        MonitorAuthorityLease lease;
        lock (_gate)
        {
            if (!IsSubtitleGrantCurrentNoLock(grant)) throw new MonitorAuthorityRetiredException();
            lease = _lease!;
        }
        try
        {
            var result = await read(lease).ConfigureAwait(false);
            lock (_gate)
                if (!IsSubtitleGrantCurrentNoLock(grant)) throw new MonitorAuthorityRetiredException();
            return result;
        }
        catch (Exception error) when (IsSubtitleAccessDenied(error) && !ct.IsCancellationRequested)
        {
            if (!RevokeDeniedSubtitleGrant(grant)) throw new MonitorAuthorityRetiredException();
            throw;
        }
    }

    private bool RevokeDeniedSubtitleGrant(long grant)
    {
        lock (_gate)
        {
            if (!IsSubtitleGrantCurrentNoLock(grant)) return false;
            _subtitleReadVersion++;
            _subtitleRead = null;
            RevokeSubtitleGrantNoLock(error: true);
            _subtitleJobs = _subtitleJobs with { Loading = false };
            var now = _scheduler.UtcNow;
            _subtitleCapabilityDue = now + IdleSubtitlePoll;
            ArmSubtitlePollNoLock(_lease!, now);
            _version++;
        }
        Publish();
        return true;
    }

    public async Task<AdminSubtitleCancelResult> CancelSubtitleJobAsync(long grant, AdminSubtitleJob job)
    {
        MonitorAuthorityLease lease;
        Task request;
        lock (_gate)
        {
            if (!job.IsActive || string.IsNullOrEmpty(job.Id) || !IsSubtitleGrantCurrentNoLock(grant) ||
                _subtitleJobs.PendingCancellations.Contains(job.Id)) return AdminSubtitleCancelResult.Retired;
            _subtitleJobs = _subtitleJobs with { PendingCancellations = [.. _subtitleJobs.PendingCancellations, job.Id] };
            _version++;
            lease = _lease!;
            request = _api.CancelSubtitleJobAsync(lease, job.Id);
        }
        Publish();
        var result = AdminSubtitleCancelResult.Acknowledged;
        try { await request.ConfigureAwait(false); }
        catch (Exception error)
        {
            result = AdminSubtitleCancelResult.Failed;
            if (IsSubtitleAccessDenied(error)) RevokeDeniedSubtitleGrant(grant);
        }
        lock (_gate)
        {
            // A concurrent read can revoke the grant without retiring the administrator who sent the POST.
            if (!IsSubtitleGrantCurrentNoLock(grant))
                return result == AdminSubtitleCancelResult.Failed && ReferenceEquals(_lease, lease) && lease.IsCurrent
                    ? AdminSubtitleCancelResult.Failed : AdminSubtitleCancelResult.Retired;
            _subtitleJobs = _subtitleJobs with
            {
                PendingCancellations = _subtitleJobs.PendingCancellations.Where(id => id != job.Id).ToArray(),
                QueueRevision = _subtitleJobs.QueueRevision + 1,
            };
            _version++;
        }
        _ = RefreshSubtitleQueueAfterCancelAsync(grant);
        Publish();
        return result;
    }

    private async Task RefreshSubtitleQueueAfterCancelAsync(long grant)
    {
        Task? preceding;
        lock (_gate) preceding = _subtitleRead;
        if (preceding != null) await preceding.ConfigureAwait(false);
        lock (_gate)
        {
            if (!IsSubtitleGrantCurrentNoLock(grant)) return;
            _subtitleQueueDue = default;
            _ = StartSubtitleJobsRead(forceCapability: false);
        }
    }
}
