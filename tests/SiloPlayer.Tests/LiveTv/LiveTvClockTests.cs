using System.Collections.Concurrent;
using SiloPlayer.Core.Services.LiveTv;

namespace SiloPlayer.Tests.LiveTv;

/// <summary>The clock the app uses: everything it runs comes through its context, and a wait called off stays off.</summary>
public sealed class LiveTvClockTests
{
    /// <summary>A thread that runs what is posted only when the test says so.</summary>
    private sealed class Turns : SynchronizationContext
    {
        private readonly BlockingCollection<(SendOrPostCallback Run, object? State)> _posted = new();
        public override void Post(SendOrPostCallback d, object? state) => _posted.Add((d, state));
        public bool Take(int waitMs = 5_000)
        {
            if (!_posted.TryTake(out var turn, waitMs)) return false;
            turn.Run(turn.State);
            return true;
        }
    }

    [Fact]
    public void AWaitDisposedAfterItFellDueAndBeforeItsTurnDoesNotRun()
    {
        var turns = new Turns();
        var clock = new SynchronizationContextLiveClock(turns);
        var ran = 0;
        var wait = clock.After(1, () => ran++);
        Thread.Sleep(100);
        wait.Dispose();
        Assert.True(turns.Take());
        Assert.Equal(0, ran);
        clock.After(0, () => ran++);
        Assert.True(turns.Take());
        Assert.Equal(1, ran);
        Assert.False(turns.Take(50));
    }

    [Fact]
    public void AnAnswerComesBackInALaterTurnAndADeadlineAnswersOnce()
    {
        var turns = new Turns();
        var clock = new SynchronizationContextLiveClock(turns);
        var said = new List<string>();
        clock.Observe(() => Task.FromResult("done"), said.Add, error => said.Add(error.Message));
        clock.Observe<string>(() => throw new InvalidOperationException("thrown"), said.Add, error => said.Add(error.Message));
        Assert.Empty(said);
        Assert.True(turns.Take() && turns.Take());
        Assert.Equal(["done", "thrown"], said);

        said.Clear();
        var answer = new TaskCompletionSource<string>();
        var token = CancellationToken.None;
        clock.ObserveWithin(10, ct =>
        {
            token = ct;
            return answer.Task;
        }, said.Add, error => said.Add(error.GetType().Name));
        Assert.True(turns.Take());
        Assert.True(token.IsCancellationRequested);
        answer.SetResult("late");
        Assert.True(turns.Take());
        Assert.Equal(["TimeoutException"], said);
    }
}
