using SiloPlayer.Core.Services.Tv;

namespace SiloPlayer.Tests.LiveGuide;

public sealed class TvLineupRevisionTests
{
    [Fact]
    public void TheFirstOneHeardIsABaselineAndMovesNoKey()
    {
        var lineup = new TvLineupRevision();
        var changed = 0;
        lineup.Changed += () => changed++;
        var ticket = lineup.TakeTicket();
        Assert.Equal(TvLineupRevision.FirstKey, lineup.KeyAfter(ticket, "a"));
        Assert.Equal(TvRevisionVerdict.Current, lineup.Judge(ticket, "a"));
        Assert.Equal(TvRevisionVerdict.Current, lineup.Judge(ticket, "a"));
        Assert.Equal(("a", TvLineupRevision.FirstKey, 0), (lineup.Current!, lineup.Key, changed));
    }

    [Fact]
    public void AnotherOneFromAReadStartedNowIsNewerAndFromAnEarlierReadIsOlder()
    {
        var lineup = new TvLineupRevision();
        lineup.Judge(lineup.TakeTicket(), "a");
        var early = lineup.TakeTicket();
        var changed = 0;
        lineup.Changed += () => changed++;

        Assert.Equal("b", lineup.KeyAfter(early, "b"));
        Assert.Equal(TvRevisionVerdict.Newer, lineup.Judge(early, "b"));
        Assert.Equal(("b", "b", 1), (lineup.Current!, lineup.Key, changed));
        // Out since before the change: what it says of the old lineup changes nothing.
        Assert.Null(lineup.KeyAfter(early, "a"));
        Assert.Equal(TvRevisionVerdict.Older, lineup.Judge(early, "a"));
        Assert.Equal(TvRevisionVerdict.Current, lineup.Judge(early, "b"));
        Assert.Equal(("b", 1), (lineup.Current!, changed));
    }

    [Fact]
    public void TwoServersThatDisagreeAreFollowedOneRoundTripAtATime()
    {
        var lineup = new TvLineupRevision();
        lineup.Judge(lineup.TakeTicket(), "a");
        // Four reads out at once, answered by turns by a server that has moved and one that has not.
        var tickets = Enumerable.Range(0, 4).Select(_ => lineup.TakeTicket()).ToList();
        Assert.Equal(TvRevisionVerdict.Newer, lineup.Judge(tickets[0], "b"));
        Assert.Equal(TvRevisionVerdict.Older, lineup.Judge(tickets[1], "a"));
        Assert.Equal(TvRevisionVerdict.Current, lineup.Judge(tickets[2], "b"));
        Assert.Equal(TvRevisionVerdict.Older, lineup.Judge(tickets[3], "a"));
        // Only a read started after the move can move it again.
        Assert.Equal(TvRevisionVerdict.Newer, lineup.Judge(lineup.TakeTicket(), "a"));
    }

    [Fact]
    public void ARevisionTheServerSaysOutrightIsTakenAsItComes()
    {
        var lineup = new TvLineupRevision();
        var changed = 0;
        lineup.Changed += () => changed++;
        lineup.Push("a");
        Assert.Equal((TvLineupRevision.FirstKey, 0), (lineup.Key, changed));
        var ticket = lineup.TakeTicket();
        lineup.Push("b");
        lineup.Push("b");
        Assert.Equal(("b", 1), (lineup.Key, changed));
        Assert.Equal(TvRevisionVerdict.Older, lineup.Judge(ticket, "a"));
    }
}
