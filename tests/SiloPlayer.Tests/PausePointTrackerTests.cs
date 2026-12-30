using SiloPlayer.Core.Services.WatchCompanion;

namespace SiloPlayer.Tests;

public sealed class PausePointTrackerTests
{
    private readonly DashboardManualTime _clock = new();
    private readonly CompanionStore _store = new();
    private readonly PausePointTracker _pause;

    public PausePointTrackerTests() => _pause = new(_store, _clock);

    private void Observe(bool paused, long number) => _store.Mutate(() => _pause.Observe(paused, number, 1213));
    private void Accept(long number, double position) => _store.Mutate(() => _pause.Accept((number, position)));
    private void Hold() => _clock.Advance(PausePointTracker.Hold);

    [Fact]
    public void APauseCountsAfterTwoSeconds()
    {
        Observe(true, 1);
        Accept(1, 1213.7);
        _clock.Advance(TimeSpan.FromMilliseconds(1_900));
        Assert.Null(_pause.Point);
        Assert.False(_pause.Holding);

        _clock.Advance(TimeSpan.FromMilliseconds(100));

        Assert.Equal(1213, _pause.Point);
        Assert.True(_pause.Holding);
    }

    [Fact]
    public void AShortPauseLeavesNoPoint()
    {
        Observe(true, 1);
        Accept(1, 1213);
        _clock.Advance(TimeSpan.FromSeconds(1));
        Observe(false, 1);
        Hold();
        Assert.Null(_pause.Point);
    }

    [Fact]
    public void ThePointWaitsForTheReceiptOfItsOwnPause()
    {
        // The first pause's report is still on its way when the viewer plays on and pauses again.
        Observe(true, 1);
        Observe(false, 1);
        Observe(true, 2);
        Accept(1, 1213);
        Hold();
        Assert.Null(_pause.Point);
        Assert.False(_pause.Holding);

        Accept(2, 1813);

        Assert.Equal(1813, _pause.Point);
        Assert.True(_pause.Holding);
    }

    [Fact]
    public void LaterReportsOfTheSamePauseNeverMoveThePoint()
    {
        Observe(true, 1);
        Accept(1, 1213);
        Hold();
        Accept(1, 250);
        Assert.Equal(1213, _pause.Point);
        Observe(true, 1);
        Assert.Equal(1213, _pause.Point);
    }

    [Fact]
    public void ThePointOutlivesThePauseUntilTheNextSustainedOne()
    {
        Observe(true, 1);
        Accept(1, 1213);
        Hold();
        _store.Mutate(_pause.Dismiss);
        Assert.True(_pause.Dismissed);
        Observe(false, 1);
        _store.Mutate(() => _pause.Accept(null));
        Assert.Equal(1213, _pause.Point);
        Assert.False(_pause.Holding);

        Observe(true, 2);
        Accept(2, 1500);
        Assert.False(_pause.Dismissed);
        Assert.Equal(1213, _pause.Point);
        Hold();
        Assert.Equal(1500, _pause.Point);
    }

    [Fact]
    public void AnotherFileForgetsThePointAndThePauseUnderWay()
    {
        Observe(true, 1);
        Accept(1, 1213);
        _store.Mutate(_pause.Reset);
        Hold();
        Assert.Null(_pause.Point);
        // Still paused in the new file: that is not a pause of it.
        Observe(true, 1);
        Hold();
        Assert.Null(_pause.Point);
    }

    [Fact]
    public void TheEndOfTheMediaIsNoPauseAndSpendsItsNumber()
    {
        _store.Mutate(() => _pause.Observe(true, 1, 1213, ended: true));
        Accept(1, 1213);
        Hold();
        Assert.Null(_pause.Point);
        // A seek back leaves the video paused: that is still not a pause of the viewer's.
        Observe(true, 1);
        Hold();
        Assert.Null(_pause.Point);
        Observe(false, 1);
        Observe(true, 2);
        Accept(2, 900);
        Hold();
        Assert.Equal(900, _pause.Point);
    }

    [Fact]
    public void ADroppedPausesNumberIsSpentWhenThePlayerGivesItLater()
    {
        Observe(true, 0);
        _store.Mutate(() => _pause.Follow(1213, null, inRoom: false, enabled: false));
        Observe(true, 1);
        _store.Mutate(() => _pause.Follow(1213, null, inRoom: false, enabled: true));
        Accept(1, 1213);
        Hold();
        Assert.Null(_pause.Point);
        Assert.False(_pause.Holding);
    }
}
