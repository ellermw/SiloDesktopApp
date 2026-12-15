using System.Net;
using SiloPlayer.Core.Models.Admin;
using SiloPlayer.Core.Services.Admin;

namespace SiloPlayer.Tests;

public sealed partial class ServerActivityStoreTests
{
    private const string SubtitlePath = "/api/v2/admin/subtitle-jobs";
    private const string SubtitleCapability = """{"state":"available","available":true,"allowed":true}""";
    private const string SubtitleQueue = """
        {"items":[{"id":"9007199254740993","media_file_id":"42","title":"Example","requester":"alex",
        "kind":"translate","status":"running","language":"de","progress":0.5,"updated_at":"2026-01-02T03:04:05.678Z"}],
        "page":{"has_more":true,"next_cursor":"opaque/+"},"total":12}
        """;

    [Fact]
    public async Task SubtitleJobs_OlderServerMakesNoQueueOrHistoryRead()
    {
        using var h = new Harness();
        using var demand = h.Store.AcquireReads();
        await Until(() => h.HitCount(SubtitlePath + "/capabilities") == 1 && !h.Store.Current.SubtitleJobs.Loading);
        Assert.Equal(1, h.HitCount(SubtitlePath + "/capabilities"));
        Assert.False(h.Store.Current.SubtitleJobs.Available);
        Assert.False(h.Store.Current.SubtitleJobs.HasError);
        Assert.Equal(0, h.HitCount(SubtitlePath));
        Assert.Equal(0, h.HitCount(SubtitlePath + "/history"));
    }

    [Fact]
    public async Task SubtitleJobs_ActivePollIsSharedAndStopsWithTheLastConsumer()
    {
        using var h = new Harness();
        h.Override = path => Task.FromResult(path switch
        {
            SubtitlePath + "/capabilities" => AdminMonitorKit.Json(SubtitleCapability),
            SubtitlePath => AdminMonitorKit.Json(SubtitleQueue),
            _ => AdminMonitorKit.Json("{}", HttpStatusCode.NotFound),
        });
        using (h.Store.AcquireReads())
        using (h.Store.AcquireReads())
        {
            await Until(() => h.Store.Current.SubtitleJobs.FirstPage != null && !h.Store.Current.SubtitleJobs.Loading);
            Assert.Equal(1, h.HitCount(SubtitlePath));
            Assert.Equal(1, h.HitCount(SubtitlePath + "/capabilities"));
            Assert.Equal(12, ServerActivityPresentation.Build(h.Store.Current).SubtitleJobCount);
            Assert.Equal(0, h.HitCount(SubtitlePath + "/history"));
            h.Scheduler.Advance(TimeSpan.FromSeconds(5));
            await Until(() => h.HitCount(SubtitlePath) == 2);
        }
        h.Scheduler.Advance(TimeSpan.FromMinutes(10));
        Assert.Equal(2, h.HitCount(SubtitlePath));
    }

    [Fact]
    public async Task SubtitleJobs_TransientFailureRetainsRowsButAccessLossRetiresEveryRead()
    {
        using var h = new Harness();
        var capabilityStatus = HttpStatusCode.OK;
        var historyStatus = HttpStatusCode.OK;
        var continuation = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var continuationStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var queueReads = 0;
        h.Override = path =>
        {
            if (path == SubtitlePath + "/capabilities")
                return Task.FromResult(AdminMonitorKit.Json(SubtitleCapability, capabilityStatus));
            if (path == SubtitlePath + "/history")
                return Task.FromResult(AdminMonitorKit.Json("""{"recent":[],"completed":0,"failed":0,"languages":[]}""", historyStatus));
            if (path == SubtitlePath && Interlocked.Increment(ref queueReads) == 2)
            {
                continuationStarted.TrySetResult();
                return continuation.Task;
            }
            return Task.FromResult(path == SubtitlePath
                ? AdminMonitorKit.Json(SubtitleQueue)
                : AdminMonitorKit.Json("{}", HttpStatusCode.NotFound));
        };
        using var demand = h.Store.AcquireReads();
        await Until(() => h.Store.Current.SubtitleJobs.FirstPage != null && !h.Store.Current.SubtitleJobs.Loading);
        var grant = h.Store.Current.SubtitleJobs.Grant;
        var delayed = h.Store.ReadSubtitleJobsPageAsync(grant, "opaque/+", CancellationToken.None);
        await continuationStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        capabilityStatus = HttpStatusCode.ServiceUnavailable;
        await h.Store.RefreshSubtitleJobsAsync();
        Assert.True(h.Store.Current.SubtitleJobs.HasError);
        Assert.Equal(12, h.Store.Current.SubtitleJobs.FirstPage?.Total);

        historyStatus = HttpStatusCode.Forbidden;
        await Assert.ThrowsAsync<Core.Api.ApiException>(() =>
            h.Store.ReadSubtitleJobsHistoryAsync(grant, AdminSubtitleJobPeriod.Day, CancellationToken.None));
        Assert.False(h.Store.Current.SubtitleJobs.Available);
        Assert.Null(h.Store.Current.SubtitleJobs.FirstPage);
        continuation.TrySetResult(AdminMonitorKit.Json(SubtitleQueue));
        await Assert.ThrowsAsync<Core.Services.MonitorAuthorityRetiredException>(async () => { await delayed; });

        await h.Store.RefreshSubtitleJobsAsync();
        Assert.False(h.Store.Current.SubtitleJobs.Available);
        Assert.Equal(0, ServerActivityPresentation.Build(h.Store.Current).SubtitleJobCount);
        capabilityStatus = HttpStatusCode.OK;
        await h.Store.RefreshSubtitleJobsAsync();
        Assert.True(h.Store.Current.SubtitleJobs.Available);
        Assert.NotEqual(grant, h.Store.Current.SubtitleJobs.Grant);
    }

    [Fact]
    public async Task SubtitleJobs_ConcurrentCancellationUsesOnePostAndRetiredAuthorityCannotRepeatIt()
    {
        using var h = new Harness();
        var post = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Override = path => path switch
        {
            SubtitlePath + "/capabilities" => Task.FromResult(AdminMonitorKit.Json(SubtitleCapability)),
            SubtitlePath => Task.FromResult(AdminMonitorKit.Json(SubtitleQueue)),
            SubtitlePath + "/9007199254740993/cancel" => post.Task,
            _ => Task.FromResult(AdminMonitorKit.Json("{}", HttpStatusCode.NotFound)),
        };
        using var demand = h.Store.AcquireReads();
        await Until(() => h.Store.Current.SubtitleJobs.FirstPage != null && !h.Store.Current.SubtitleJobs.Loading);
        var snapshot = h.Store.Current.SubtitleJobs;
        var job = Assert.Single(snapshot.FirstPage!.Items);
        var awaiting = h.Store.CancelSubtitleJobAsync(snapshot.Grant, job);
        Assert.Equal(AdminSubtitleCancelResult.Retired, await h.Store.CancelSubtitleJobAsync(snapshot.Grant, job));
        Assert.Equal(job.Id, Assert.Single(h.Store.Current.SubtitleJobs.PendingCancellations));
        h.Authority.Retire();
        post.SetResult(new HttpResponseMessage(HttpStatusCode.NoContent));
        Assert.Equal(AdminSubtitleCancelResult.Retired, await awaiting);
        Assert.Equal(AdminSubtitleCancelResult.Retired, await h.Store.CancelSubtitleJobAsync(snapshot.Grant, job));
        Assert.Equal(1, h.HitCount(SubtitlePath + "/9007199254740993/cancel"));
    }
}
