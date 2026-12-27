using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Admin;
using SiloPlayer.Core.Services.Admin;
using static SiloPlayer.Tests.AdminTvSourcesPump;

namespace SiloPlayer.Tests;

public sealed class AdminTvRefreshJobTests
{
    private static AdminTvSourcesJob Job(string state) => SiloApiClient.AdminTvSourcesParse<AdminTvSourcesJob>(AdminTvSourcesServer.Job(state));

    /// <summary>A refresh whose job answers what the test says, one read after the other; the last answer stays.</summary>
    private sealed class Bench : IDisposable
    {
        public DashboardManualTime Time { get; } = new();
        public CancellationTokenSource Owner { get; } = new();
        public List<bool> Starts { get; } = [];
        public Queue<Func<AdminTvSourcesJob?>> Answers { get; } = new();
        public int Reads { get; private set; }
        public int Settled { get; private set; }
        public bool SettleFails { get; set; }
        public List<AdminTvRefreshPhase> Seen { get; } = [];
        public AdminTvRefreshJob Refresh { get; }
        public AdminTvSourcesJob First { get; set; } = Job("queued");

        public Bench(params Func<AdminTvSourcesJob?>[] answers)
        {
            foreach (var answer in answers) Answers.Enqueue(answer);
            Refresh = new((force, _) => { Starts.Add(force); return Task.FromResult(First); }, (_, _) =>
            {
                Reads++;
                var answer = Answers.Count > 1 ? Answers.Dequeue() : Answers.Peek();
                return Task.FromResult(answer());
            }, () => { Settled++; return SettleFails ? Task.FromException(new InvalidOperationException()) : Task.CompletedTask; }, () => Seen.Add(Refresh!.State.Phase), Time);
        }

        /// <summary>Moves the clock on, one read at a time, until the refresh is over.</summary>
        public async Task EndAsync(int reads)
        {
            for (var i = 0; i < reads && Refresh.State.IsRunning; i++)
            {
                Time.Advance(AdminTvRefreshJob.Every);
                await Task.Yield();
                await Task.Yield();
                await Task.Yield();
            }
            await UntilAsync(() => !Refresh.State.IsRunning, "the refresh to end");
        }

        public void Dispose() => Refresh.Dispose();
    }

    [Fact]
    public void ItIsReadUntilItEndsAndTheSourceAfterIt() => Run(async () =>
    {
        using var bench = new Bench(() => Job("running"), () => Job("succeeded"));
        _ = bench.Refresh.StartAsync(force: false, bench.Owner.Token);
        Assert.True(bench.Refresh.State.IsRunning);
        // A second press starts nothing.
        await bench.Refresh.StartAsync(force: true, bench.Owner.Token);
        await bench.EndAsync(5);
        Assert.Equal([false], bench.Starts);
        Assert.Equal(2, bench.Reads);
        Assert.Equal(1, bench.Settled);
        Assert.True(bench.Refresh.State is { Phase: AdminTvRefreshPhase.Done, Job.State: "succeeded", ReadFailed: false });
        Assert.Equal([AdminTvRefreshPhase.Starting, AdminTvRefreshPhase.Running, AdminTvRefreshPhase.Running, AdminTvRefreshPhase.Running, AdminTvRefreshPhase.Reading, AdminTvRefreshPhase.Done], bench.Seen);
    });

    [Fact]
    public void AJobAnsweredAlreadyFinishedIsNotRead() => Run(async () =>
    {
        using var bench = new Bench(() => null) { First = Job("failed") };
        await bench.Refresh.StartAsync(force: false, bench.Owner.Token);
        Assert.Equal(0, bench.Reads);
        Assert.Equal(AdminTvRefreshPhase.Done, bench.Refresh.State.Phase);
    });

    [Fact]
    public void AJobTheServerDoesNotKnowIsUnknownAndNotFailed() => Run(async () =>
    {
        using var bench = new Bench(() => null);
        _ = bench.Refresh.StartAsync(force: false, bench.Owner.Token);
        await bench.EndAsync(3);
        Assert.Equal(1, bench.Reads);
        Assert.Equal(1, bench.Settled);
        Assert.Equal(AdminTvRefreshPhase.Unknown, bench.Refresh.State.Phase);
    });

    [Fact]
    public void ThreeLostReadsInARowAreToleratedAndTheFourthIsNot() => Run(async () =>
    {
        static AdminTvSourcesJob? Lost() => throw new HttpRequestException("lost");
        using (var bench = new Bench(Lost, Lost, Lost, () => Job("running"), Lost, Lost, Lost, () => Job("succeeded")))
        {
            _ = bench.Refresh.StartAsync(force: false, bench.Owner.Token);
            await bench.EndAsync(12);
            Assert.Equal(8, bench.Reads);
            Assert.Equal(AdminTvRefreshPhase.Done, bench.Refresh.State.Phase);
        }
        using (var bench = new Bench(Lost))
        {
            _ = bench.Refresh.StartAsync(force: false, bench.Owner.Token);
            await bench.EndAsync(12);
            Assert.Equal(4, bench.Reads);
            Assert.True(bench.Refresh.State is { Phase: AdminTvRefreshPhase.Failed, Error: HttpRequestException });
            // What happened is learned from the source all the same.
            Assert.Equal(1, bench.Settled);
        }
    });

    [Fact]
    public void AJobThatNeverEndsIsGivenUpAfterTenMinutesWithoutCallingItFailed() => Run(async () =>
    {
        using var bench = new Bench(() => Job("running"));
        _ = bench.Refresh.StartAsync(force: false, bench.Owner.Token);
        await bench.EndAsync(500);
        Assert.Equal(AdminTvRefreshPhase.StillRunning, bench.Refresh.State.Phase);
        Assert.Equal(400, bench.Reads);
    });

    [Fact]
    public void WhenTheSourceCannotBeReadAfterItOnlyThatReadIsTriedAgain() => Run(async () =>
    {
        using var bench = new Bench(() => Job("succeeded")) { SettleFails = true };
        _ = bench.Refresh.StartAsync(force: true, bench.Owner.Token);
        await bench.EndAsync(3);
        Assert.True(bench.Refresh.State is { Phase: AdminTvRefreshPhase.Done, ReadFailed: true });
        bench.SettleFails = false;
        await bench.Refresh.ReadAgainAsync(bench.Owner.Token);
        Assert.True(bench.Refresh.State is { Phase: AdminTvRefreshPhase.Done, ReadFailed: false });
        // A forced refresh is never sent twice.
        Assert.Equal([true], bench.Starts);
        Assert.Equal(2, bench.Settled);
        await bench.Refresh.ReadAgainAsync(bench.Owner.Token);
        Assert.Equal(2, bench.Settled);
    });

    [Fact]
    public void LeavingThePageStopsTheReads() => Run(async () =>
    {
        using var bench = new Bench(() => Job("running"));
        var run = bench.Refresh.StartAsync(force: false, bench.Owner.Token);
        bench.Owner.Cancel();
        await run;
        bench.Time.Advance(TimeSpan.FromMinutes(1));
        await RestAsync();
        Assert.Equal(0, bench.Reads);
        Assert.Equal(0, bench.Settled);
    });
}
