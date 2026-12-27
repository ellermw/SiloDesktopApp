using SiloPlayer.Core.Models.Admin;

namespace SiloPlayer.Core.Services.Admin;

public enum AdminTvRefreshPhase
{
    Idle,
    /// <summary>The refresh was asked for.</summary>
    Starting,
    Running,
    /// <summary>The job is over and the source is being read again.</summary>
    Reading,
    Done,
    /// <summary>The server no longer knows the job. Not a failure.</summary>
    Unknown,
    /// <summary>Still running when the page stopped following it. Not a failure either.</summary>
    StillRunning,
    Failed,
}

/// <summary>Where a refresh is, or how it ended.</summary>
/// <param name="ReadFailed">It ended as it says, and the source could not be read since.</param>
public sealed record AdminTvRefreshState(AdminTvRefreshPhase Phase, AdminTvSourcesJob? Job = null, Exception? Error = null, bool ReadFailed = false)
{
    public static AdminTvRefreshState Idle { get; } = new(AdminTvRefreshPhase.Idle);
    public bool IsRunning => Phase is AdminTvRefreshPhase.Starting or AdminTvRefreshPhase.Running or AdminTvRefreshPhase.Reading;
    /// <summary>The refresh added channels.</summary>
    public bool AddedChannels => Phase == AdminTvRefreshPhase.Done && Job?.Refresh?.Added > 0;
}

/// <summary>
/// One refresh at a time (WebUI <c>useRefreshJob</c>, <c>followJob</c>): it starts the refresh, follows its job, and has the source read again once
/// the job is over or the server no longer knows it. Leaving the page stops the reads, not the job.
/// </summary>
/// <param name="start">Starts a refresh; true applies what it reads even when it would be held.</param>
/// <param name="read">Reads the job, or answers null when the server does not know it.</param>
/// <param name="settled">Reads the source again.</param>
public sealed class AdminTvRefreshJob(Func<bool, CancellationToken, Task<AdminTvSourcesJob>> start, Func<string, CancellationToken, Task<AdminTvSourcesJob?>> read,
    Func<Task> settled, Action changed, TimeProvider time) : IDisposable
{
    /// <summary>How long between two reads of a running job.</summary>
    public static readonly TimeSpan Every = TimeSpan.FromMilliseconds(1500);
    /// <summary>How long a job is followed before the page stops asking.</summary>
    public static readonly TimeSpan GiveUpAfter = TimeSpan.FromMinutes(10);
    private const int ReadsLost = 4;

    private CancellationTokenSource? _running;

    public AdminTvRefreshState State { get; private set; } = AdminTvRefreshState.Idle;

    /// <summary>Starts a refresh, unless one is being followed.</summary>
    public async Task StartAsync(bool force, CancellationToken owner)
    {
        if (_running != null || owner.IsCancellationRequested) return;
        AdminTvRefreshState result;
        var running = _running = CancellationTokenSource.CreateLinkedTokenSource(owner);
        try
        {
            Say(running, new(AdminTvRefreshPhase.Starting));
            result = await FollowAsync(await start(force, running.Token), running);
        }
        catch (Exception error)
        {
            if (running.IsCancellationRequested) return;
            result = new(AdminTvRefreshPhase.Failed, Error: error);
        }
        finally { End(running); }
        await SettleAsync(result, owner);
    }

    /// <summary>Reads the source again after that read failed. Only that: a forced refresh must never be sent twice.</summary>
    public Task ReadAgainAsync(CancellationToken owner) => State.ReadFailed ? SettleAsync(State with { ReadFailed = false }, owner) : Task.CompletedTask;

    private async Task<AdminTvRefreshState> FollowAsync(AdminTvSourcesJob job, CancellationTokenSource running)
    {
        var began = time.GetUtcNow();
        var failures = 0;
        Say(running, new(AdminTvRefreshPhase.Running, job));
        while (job.IsRunning)
        {
            if (time.GetUtcNow() - began >= GiveUpAfter) return new(AdminTvRefreshPhase.StillRunning);
            await Task.Delay(Every, time, running.Token);
            AdminTvSourcesJob? next;
            try
            {
                next = await read(job.Id, running.Token);
                failures = 0;
            }
            catch (Exception) when (!running.IsCancellationRequested)
            {
                if (++failures >= ReadsLost) throw;
                continue;
            }
            if (next == null) return new(AdminTvRefreshPhase.Unknown);
            job = next;
            Say(running, new(AdminTvRefreshPhase.Running, job));
        }
        return new(AdminTvRefreshPhase.Done, job);
    }

    private async Task SettleAsync(AdminTvRefreshState result, CancellationToken owner)
    {
        if (_running != null || owner.IsCancellationRequested) return;
        var running = _running = CancellationTokenSource.CreateLinkedTokenSource(owner);
        var failed = false;
        Say(running, new(AdminTvRefreshPhase.Reading));
        try { await settled(); }
        catch (Exception) { failed = true; }
        // Over before it is said, so that whoever hears it can start another.
        var left = running.IsCancellationRequested;
        End(running);
        if (left) return;
        State = result with { ReadFailed = failed };
        changed();
    }

    private void Say(CancellationTokenSource running, AdminTvRefreshState state)
    {
        if (running.IsCancellationRequested) return;
        State = state;
        changed();
    }

    private void End(CancellationTokenSource running)
    {
        if (ReferenceEquals(_running, running)) _running = null;
        running.Dispose();
    }

    /// <summary>Stops following. The refresh itself goes on.</summary>
    public void Dispose()
    {
        try { _running?.Cancel(); } catch (ObjectDisposedException) { }
        _running = null;
    }
}
