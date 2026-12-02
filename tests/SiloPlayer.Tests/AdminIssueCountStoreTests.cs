using System.Net;
using System.Threading.Channels;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Admin;

namespace SiloPlayer.Tests;

public sealed class AdminIssueCountStoreTests
{
    private sealed class PollClock : TimeProvider
    {
        private readonly DashboardManualTime _clock = new();
        private readonly Channel<TimeSpan> _scheduled = Channel.CreateUnbounded<TimeSpan>();

        public override DateTimeOffset GetUtcNow() => _clock.GetUtcNow();

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = _clock.CreateTimer(callback, state, dueTime, period);
            _scheduled.Writer.TryWrite(dueTime);
            return timer;
        }

        public void Advance(TimeSpan by) => _clock.Advance(by);
        public Task<TimeSpan> NextTimerAsync() => _scheduled.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        public async Task<bool> SchedulesAnotherPollAsync()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
            try { await _scheduled.Reader.ReadAsync(timeout.Token); return true; }
            catch (OperationCanceledException) when (timeout.IsCancellationRequested) { return false; }
        }
    }

    [Fact]
    public async Task CoalescesReadsAndCachesForTenSecondsWithAOneOffRefresh()
    {
        using var kit = AdminMonitorKit.Create();
        using var authority = new AdminMonitorAuthority(kit.Client, kit.Auth);
        using var owner = authority.Capture();
        var time = new DashboardManualTime();
        using var store = new AdminIssueCountStore(new(kit.Client), authority, time);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var held = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        kit.Http.Respond = (_, _) => { entered.TrySetResult(); return held.Task; };

        Assert.Empty(kit.Http.Requests);
        var first = store.GetAsync(owner);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        using var shortLived = authority.Capture();
        var abandoned = store.GetAsync(shortLived);
        var second = store.GetAsync(owner, force: true);
        shortLived.Dispose();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => abandoned);
        held.SetResult(Counts(1));
        Assert.Same(await first, await second);
        Assert.Single(kit.Http.Requests);
        Assert.Equal(new AdminNavBadge(AdminNavBadgeKind.Count, 1, ", 1 open issue"), store.Current);

        kit.Http.Respond = (_, _) => Task.FromResult(Counts(3));
        time.Advance(TimeSpan.FromSeconds(9));
        Assert.Equal(1, (await store.GetAsync(owner)).Open);
        Assert.Single(kit.Http.Requests);
        time.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(3, (await store.GetAsync(owner)).Open);
        Assert.Equal(new AdminNavBadge(AdminNavBadgeKind.Count, 3, ", 3 open issues"), store.Current);

        kit.Http.Respond = (_, _) => Task.FromResult(Counts(0));
        Assert.Equal(0, (await store.GetAsync(owner, force: true)).Open);
        Assert.Null(store.Current);
        Assert.Equal(3, kit.Http.Requests.Count);
    }

    [Fact]
    public async Task PollsAtSixtySecondsWhileObservedAndKeepsThePreviousCountDuringATransientFailure()
    {
        using var kit = AdminMonitorKit.Create();
        using var authority = new AdminMonitorAuthority(kit.Client, kit.Auth);
        var time = new PollClock();
        using var store = new AdminIssueCountStore(new(kit.Client), authority, time);
        var reads = 0;
        kit.Http.Respond = (_, _) => Task.FromResult(Interlocked.Increment(ref reads) switch
        {
            1 => Counts(2),
            2 => AdminMonitorKit.Json("""{"type":"dependency_unavailable","title":"Unavailable","status":503}""", HttpStatusCode.ServiceUnavailable),
            _ => Counts(4),
        });
        var changed = 0;
        void Listener() => Interlocked.Increment(ref changed);

        store.Changed += Listener;
        Assert.Equal(TimeSpan.FromSeconds(60), await time.NextTimerAsync());
        Assert.Equal(2, store.Current?.Count);
        time.Advance(TimeSpan.FromSeconds(59));
        Assert.Equal(1, reads);
        time.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(TimeSpan.FromSeconds(60), await time.NextTimerAsync());
        Assert.Equal(2, reads);
        Assert.Equal(2, store.Current?.Count);
        time.Advance(TimeSpan.FromSeconds(60));
        Assert.Equal(TimeSpan.FromSeconds(60), await time.NextTimerAsync());
        Assert.Equal(4, store.Current?.Count);
        Assert.Equal(2, changed);

        store.Changed -= Listener;
        time.Advance(TimeSpan.FromMinutes(5));
        Assert.False(await time.SchedulesAnotherPollAsync());
        Assert.Equal(3, reads);
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.NotImplemented)]
    public async Task StopsPollingAndClearsTheBadgeOnForbiddenOrUnsupported(HttpStatusCode status)
    {
        using var kit = AdminMonitorKit.Create();
        using var authority = new AdminMonitorAuthority(kit.Client, kit.Auth);
        var time = new PollClock();
        using var store = new AdminIssueCountStore(new(kit.Client), authority, time);
        var reads = 0;
        kit.Http.Respond = (_, _) => Task.FromResult(Interlocked.Increment(ref reads) == 1
            ? Counts(1) : AdminMonitorKit.Json("{}", status));
        var cleared = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        store.Changed += () => { if (store.Current == null) cleared.TrySetResult(); };
        Assert.Equal(TimeSpan.FromSeconds(60), await time.NextTimerAsync());
        Assert.NotNull(store.Current);
        time.Advance(TimeSpan.FromSeconds(60));
        await cleared.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(status == HttpStatusCode.Forbidden, store.QueueAvailable);
        Assert.False(await time.SchedulesAnotherPollAsync());
        time.Advance(TimeSpan.FromMinutes(5));
        Assert.Equal(2, reads);
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound, false)]
    [InlineData(HttpStatusCode.NotImplemented, false)]
    [InlineData(HttpStatusCode.ServiceUnavailable, true)]
    public async Task FirstProbeNotifiesRouteVisibilityEvenWithoutACount(HttpStatusCode status, bool available)
    {
        using var kit = AdminMonitorKit.Create();
        using var authority = new AdminMonitorAuthority(kit.Client, kit.Auth);
        using var store = new AdminIssueCountStore(new(kit.Client), authority);
        kit.Http.Respond = (_, _) => Task.FromResult(AdminMonitorKit.Json("{}", status));
        Assert.Null(store.QueueAvailable);
        var checkedAvailability = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        store.Changed += () => { if (store.QueueAvailable != null) checkedAvailability.TrySetResult(); };

        await checkedAvailability.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(available, store.QueueAvailable);
        Assert.Null(store.Snapshot);
    }

    [Fact]
    public async Task RetiringAnAuthorityClearsTheBadgeAndDiscardsItsInFlightResponse()
    {
        using var kit = AdminMonitorKit.Create();
        using var authority = new AdminMonitorAuthority(kit.Client, kit.Auth);
        using var owner = authority.Capture();
        using var store = new AdminIssueCountStore(new(kit.Client), authority);
        kit.Http.Respond = (_, _) => Task.FromResult(Counts(1));
        await store.GetAsync(owner);
        Assert.Equal(1, store.Current?.Count);

        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var held = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        kit.Http.Respond = (_, _) => { entered.TrySetResult(); return held.Task; };
        var pending = store.GetAsync(owner, force: true);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        kit.SetRole("user");
        Assert.Null(store.Current);
        Assert.Null(store.QueueAvailable);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        held.SetResult(Counts(99));

        kit.SetRole("admin");
        using var replacement = authority.Capture();
        kit.Http.Respond = (_, _) => Task.FromResult(Counts(4));
        Assert.Equal(4, (await store.GetAsync(replacement)).Open);
        Assert.Equal(4, store.Current?.Count);
        Assert.Equal(true, store.QueueAvailable);
    }

    private static HttpResponseMessage Counts(int open) =>
        AdminMonitorKit.Json($$"""{"open":{{open}},"resolved":17,"dismissed":8,"enabled":false}""");
}
