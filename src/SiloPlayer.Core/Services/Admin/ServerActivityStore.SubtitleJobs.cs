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

    public Task RefreshSubtitleJobsAsync() => StartSubtitleJobsRead(forceCapability: true);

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
        _subtitleJobs = AdminSubtitleJobsSnapshot.Empty with { Grant = _subtitleJobs.Grant + 1 };
    }

    private Task StartSubtitleJobsRead(bool forceCapability, bool afterCancel = false)
    {
        lock (_gate)
        {
            if (_disposed || _demand == 0 || _lease is not { IsCurrent: true } lease) return Task.CompletedTask;
            if (!afterCancel && _subtitleRead is { IsCompleted: false } running) return running;
            StopSubtitleJobsPollNoLock();
            var now = _scheduler.UtcNow;
            var checkCapability = forceCapability || now >= _subtitleCapabilityDue;
            if (!checkCapability && (!_subtitleJobs.Available || (!afterCancel && now < _subtitleQueueDue)))
            {
                if (_subtitleJobs.Available || _subtitleJobs.HasError) ArmSubtitlePollNoLock(lease, now);
                return Task.CompletedTask;
            }
            return _subtitleRead = ReadSubtitleJobsAsync(lease, ++_subtitleReadVersion, checkCapability);
        }
    }

    private async Task ReadSubtitleJobsAsync(MonitorAuthorityLease lease, long version, bool checkCapability)
    {
        await Task.Yield();
        if (!ApplySubtitleRead(lease, version, () => _subtitleJobs = _subtitleJobs with
            { Loading = _subtitleJobs.FirstPage == null })) return;
        try
        {
            if (checkCapability)
            {
                var capability = await _api.GetSubtitleJobCapabilityAsync(lease).ConfigureAwait(false);
                if (!ApplySubtitleRead(lease, version, () =>
                {
                    _subtitleCapabilityDue = _scheduler.UtcNow + SubtitleCapabilityLifetime;
                    if (!capability.CanMonitor) RevokeSubtitleGrantNoLock(error: false);
                    else _subtitleJobs = _subtitleJobs with { Available = true, HasError = false };
                }) || !capability.CanMonitor) return;
                checkCapability = false;
            }
            var page = await _api.ListSubtitleJobsAsync(lease).ConfigureAwait(false);
            ApplySubtitleRead(lease, version, () => _subtitleJobs = _subtitleJobs with { FirstPage = page, HasError = false });
        }
        catch (OperationCanceledException) when (!lease.IsCurrent) { }
        catch (Exception error)
        {
            ApplySubtitleRead(lease, version, () =>
            {
                if (IsSubtitleRefusal(error) || (checkCapability && !IsTransientSubtitleRead(error)))
                {
                    var unsupported = error is ApiException { StatusCode: 404 or 405 or 501 };
                    RevokeSubtitleGrantNoLock(error: !unsupported);
                    _subtitleCapabilityDue = _scheduler.UtcNow + (unsupported ? SubtitleCapabilityLifetime : IdleSubtitlePoll);
                }
                else
                {
                    _subtitleJobs = _subtitleJobs with { HasError = true };
                    if (checkCapability) _subtitleCapabilityDue = _scheduler.UtcNow + IdleSubtitlePoll;
                }
            });
        }
        finally
        {
            ApplySubtitleRead(lease, version, () =>
            {
                _subtitleJobs = _subtitleJobs with { Loading = false };
                var now = _scheduler.UtcNow;
                _subtitleQueueDue = now + (_subtitleJobs.FirstPage?.Items.Count > 0 ? ActiveSubtitlePoll : IdleSubtitlePoll);
                ArmSubtitlePollNoLock(lease, now);
            });
        }
    }

    private void ArmSubtitlePollNoLock(MonitorAuthorityLease lease, DateTimeOffset now)
    {
        if (_demand == 0 || (!_subtitleJobs.Available && !_subtitleJobs.HasError)) return;
        StopSubtitleJobsPollNoLock();
        var due = !_subtitleJobs.Available || _subtitleCapabilityDue < _subtitleQueueDue ? _subtitleCapabilityDue : _subtitleQueueDue;
        _subtitlePoll = _scheduler.Schedule(due - now, () =>
        {
            lock (_gate)
                if (!ReferenceEquals(_lease, lease)) return;
            _ = StartSubtitleJobsRead(forceCapability: false);
        });
    }

    private bool ApplySubtitleRead(MonitorAuthorityLease lease, long version, Action update)
    {
        lock (_gate)
        {
            if (_disposed || !ReferenceEquals(_lease, lease) || !lease.IsCurrent || version != _subtitleReadVersion) return false;
            update();
            _version++;
        }
        Publish();
        return true;
    }

    private void RevokeSubtitleGrantNoLock(bool error)
    {
        if (_subtitleJobs.Available) _subtitleJobs = _subtitleJobs with { Grant = _subtitleJobs.Grant + 1 };
        _subtitleJobs = _subtitleJobs with { Available = false, HasError = error, FirstPage = null, PendingCancellations = [] };
    }

    private static bool IsSubtitleRefusal(Exception error) => error is ApiException { StatusCode: 401 or 403 or 404 or 405 or 501 };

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
        catch (Exception error) when (IsSubtitleRefusal(error) && !ct.IsCancellationRequested)
        {
            lock (_gate)
            {
                if (!IsSubtitleGrantCurrentNoLock(grant)) throw new MonitorAuthorityRetiredException();
                _subtitleReadVersion++;
                _subtitleRead = null;
                RevokeSubtitleGrantNoLock(error: true);
                _subtitleJobs = _subtitleJobs with { Loading = false };
                var now = _scheduler.UtcNow;
                _subtitleCapabilityDue = now + IdleSubtitlePoll;
                ArmSubtitlePollNoLock(lease, now);
                _version++;
            }
            Publish();
            throw;
        }
    }

    public async Task<AdminSubtitleCancelResult> CancelSubtitleJobAsync(long grant, AdminSubtitleJob job)
    {
        Task request;
        lock (_gate)
        {
            if (!job.IsActive || string.IsNullOrEmpty(job.Id) || !IsSubtitleGrantCurrentNoLock(grant) ||
                _subtitleJobs.PendingCancellations.Contains(job.Id)) return AdminSubtitleCancelResult.Retired;
            _subtitleJobs = _subtitleJobs with { PendingCancellations = [.. _subtitleJobs.PendingCancellations, job.Id] };
            _version++;
            request = _api.CancelSubtitleJobAsync(_lease!, job.Id);
        }
        Publish();
        var result = AdminSubtitleCancelResult.Acknowledged;
        try { await request.ConfigureAwait(false); }
        catch (Exception) { result = AdminSubtitleCancelResult.Failed; }
        lock (_gate)
        {
            if (!IsSubtitleGrantCurrentNoLock(grant)) return AdminSubtitleCancelResult.Retired;
            _subtitleJobs = _subtitleJobs with
            {
                PendingCancellations = _subtitleJobs.PendingCancellations.Where(id => id != job.Id).ToArray(),
                QueueRevision = _subtitleJobs.QueueRevision + 1,
            };
            _version++;
        }
        _ = StartSubtitleJobsRead(forceCapability: false, afterCancel: true);
        Publish();
        return result;
    }
}
