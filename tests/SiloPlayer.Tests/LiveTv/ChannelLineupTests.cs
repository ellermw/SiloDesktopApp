using SiloPlayer.Core.Models.LiveTv;
using SiloPlayer.Core.Services.LiveTv;

namespace SiloPlayer.Tests.LiveTv;

/// <summary>Ported from the WebUI's <c>useChannelLineup.test.tsx</c>, with the revision rule of <c>tvRevision.ts</c>.</summary>
public sealed class ChannelLineupTests
{
    /// <summary>A server with a lineup of its own.</summary>
    internal sealed class Server
    {
        public FakeLiveClock Clock { get; } = new();
        public TvLineupRevision Revision { get; } = new();
        public List<TvPlayChannel> Channels { get; set; }
        public string Said { get; set; } = "rev";
        public List<TvPlayChannelQuery> Asked { get; } = [];
        public Func<TvPlayChannelQuery, Task?>? Before { get; set; }

        public Server(int count = 1_000) => Channels = Numbered(count);

        public static List<TvPlayChannel> Numbered(int count)
            => [.. Enumerable.Range(1, count).Select(i => new TvPlayChannel { Id = $"ch-{i}", Name = $"Channel {i}", Number = $"{i}", Mode = "live" })];

        public async Task<TvPlayChannelList> Read(TvPlayChannelQuery query, CancellationToken ct)
        {
            Asked.Add(query);
            var said = Said;
            if (Before?.Invoke(query) is { } wait) await wait;
            ct.ThrowIfCancellationRequested();
            var offset = query.Offset ?? 0;
            if (query.Around != null)
            {
                var at = Channels.FindIndex(channel => channel.Id == query.Around);
                if (at < 0) throw Problems.Of(404, "not_found");
                offset = Math.Max(0, Math.Min(at - query.Limit / 2, Channels.Count - query.Limit));
            }
            if (query.Cursor != null) offset = Channels.Count - 1;
            return new()
            {
                Items = [.. Channels.Skip(offset).Take(query.Limit)], LineupRevision = said,
                Position = new() { Offset = offset, Total = Channels.Count, PreviousCursor = "before" },
            };
        }

        public ChannelLineup Open(string channelId, string? mode = null)
        {
            var lineup = new ChannelLineup(Clock, Read, Revision, mode);
            lineup.Watch(channelId);
            return lineup;
        }
    }

    private static (string? Up, string? Down) Beside(ChannelLineup lineup) => (lineup.View.Up?.Id, lineup.View.Down?.Id);

    [Fact]
    public void KnowsTheChannelAndItsNeighboursFromOneSmallRequest()
    {
        var server = new Server(200_000);
        var lineup = server.Open("ch-150000", "live");
        Assert.Null(lineup.View.Listed);
        server.Clock.Flush();
        Assert.Equal([new TvPlayChannelQuery(11) { Around = "ch-150000", Mode = "live" }], server.Asked);
        Assert.True(lineup.View.Listed);
        Assert.True(lineup.View.HasLineup);
        Assert.Equal("Channel 150000", lineup.View.Channel?.Name);
        Assert.Equal(("ch-150001", "ch-149999"), Beside(lineup));
    }

    [Fact]
    public void StepsAlongTheChannelsItHoldsWithoutARequestAndReadsOnBeforeTheyRunOut()
    {
        var server = new Server(2_000);
        var lineup = server.Open("ch-1000");
        server.Clock.Flush();
        foreach (var number in new[] { 1001, 1002, 1003 })
        {
            lineup.Watch($"ch-{number}");
            Assert.Equal(($"ch-{number + 1}", $"ch-{number - 1}"), Beside(lineup));
        }
        Assert.Single(server.Asked);
        lineup.Watch("ch-1004");
        Assert.Equal("ch-1005", lineup.View.Up?.Id);
        Assert.Equal("ch-1004", server.Asked[1].Around);
        server.Clock.Flush();
        foreach (var number in new[] { 1005, 1006, 1007 }) lineup.Watch($"ch-{number}");
        Assert.Equal(2, server.Asked.Count);
    }

    [Fact]
    public void GoesRoundAtTheEndsReadingTheOtherEndAsOneChannel()
    {
        var server = new Server(200_000);
        var top = server.Open("ch-1");
        server.Clock.Flush();
        Assert.Equal(("ch-2", "ch-200000"), Beside(top));
        // The last channel by its place, which the count of the lineup gives.
        Assert.Equal([new TvPlayChannelQuery(11) { Around = "ch-1" }, new TvPlayChannelQuery(1) { Offset = 199_999 }], server.Asked);

        server.Asked.Clear();
        var end = server.Open("ch-200000");
        server.Clock.Flush();
        Assert.Equal(("ch-1", "ch-199999"), Beside(end));
        Assert.Equal([new TvPlayChannelQuery(11) { Around = "ch-200000" }, new TvPlayChannelQuery(1)], server.Asked);
    }

    [Theory]
    [InlineData(1, "ch-1", null, null, 1)]
    [InlineData(2, "ch-1", "ch-2", "ch-2", 1)]
    [InlineData(3, "ch-3", "ch-1", "ch-2", 1)]
    [InlineData(11, "ch-11", "ch-1", "ch-10", 1)]
    [InlineData(12, "ch-12", "ch-1", "ch-11", 2)]
    public void NeedsNoOtherReadForALineupItHoldsWhole(int count, string channelId, string? up, string? down, int asked)
    {
        var server = new Server(count);
        var lineup = server.Open(channelId);
        server.Clock.Flush();
        Assert.Equal((up, down), Beside(lineup));
        Assert.Equal(asked, server.Asked.Count);
    }

    [Fact]
    public void AChannelTheListsDoNotHoldSendsBothKeysToTheFirst()
    {
        var server = new Server();
        var lineup = server.Open("hidden");
        Assert.True(lineup.View.ResolvingFirst);
        server.Clock.Flush();
        Assert.False(lineup.View.Listed);
        Assert.False(lineup.View.ResolvingFirst);
        Assert.False(lineup.View.IsError);
        Assert.Null(lineup.View.Channel);
        Assert.Equal(("ch-1", "ch-1"), Beside(lineup));
        Assert.Equal("ch-1", lineup.View.First?.Id);
        Assert.Equal([new TvPlayChannelQuery(11) { Around = "hidden" }, new TvPlayChannelQuery(1)], server.Asked);
    }

    [Fact]
    public void AnEmptyLineupHasNowhereToGo()
    {
        var server = new Server(0);
        var lineup = server.Open("gone");
        server.Clock.Flush();
        Assert.Equal((null, null), Beside(lineup));
        Assert.False(lineup.View.HasLineup);
        Assert.False(lineup.View.ResolvingFirst);
    }

    [Fact]
    public void GoesNowhereByTheKeysUntilItKnowsWhereAChannelIs()
    {
        var server = new Server();
        var lineup = server.Open("ch-1");
        server.Clock.Flush();
        lineup.Watch("ch-1000");
        // The read around it is on its way. A second press must not go back to the first channel.
        Assert.Null(lineup.View.Listed);
        Assert.Equal((null, null), Beside(lineup));
        Assert.True(lineup.View.Reading);
        // The channel itself was read as the lineup's last: its name is there at once.
        Assert.Equal("Channel 1000", lineup.View.Channel?.Name);
        server.Clock.Flush();
        Assert.Equal(("ch-1", "ch-999"), Beside(lineup));
    }

    [Fact]
    public void ReadsAroundAChannelJumpedToAtOnceCuttingShortTheReadItNoLongerNeeds()
    {
        var server = new Server();
        var lineup = server.Open("ch-500");
        server.Clock.Flush();
        var held = new TaskCompletionSource();
        server.Before = query => query.Around == "ch-504" ? held.Task : null;
        lineup.Watch("ch-504");
        lineup.Watch("ch-900");
        server.Clock.Flush();
        Assert.Equal("ch-901", lineup.View.Up?.Id);
        held.SetResult();
        server.Clock.Flush();
        Assert.Equal("ch-901", lineup.View.Up?.Id);
    }

    [Fact]
    public void FindsTheLastChannelOfALineupThatGotShorterSinceItWasCounted()
    {
        var server = new Server();
        server.Before = query =>
        {
            if (query.Offset != null) server.Channels = Server.Numbered(800);
            return null;
        };
        var lineup = server.Open("ch-1");
        server.Clock.Flush();
        Assert.Equal("ch-800", lineup.View.Down?.Id);
        Assert.Equal("before", server.Asked[^1].Cursor);
    }

    [Fact]
    public void ListsThatCouldNotBeReadAreNotTheSameAsNotListedAndAreReadAgain()
    {
        var server = new Server { Before = _ => throw Problems.Dropped() };
        var lineup = server.Open("ch-5");
        server.Clock.Advance(2_900);
        Assert.False(lineup.View.IsError);
        server.Clock.Advance(200);
        Assert.Equal(3, server.Asked.Count);
        Assert.True(lineup.View.IsError);
        Assert.Null(lineup.View.Listed);
        Assert.False(lineup.View.ResolvingFirst);
        server.Before = null;
        lineup.Reload();
        server.Clock.Flush();
        Assert.Equal(("ch-6", "ch-4"), Beside(lineup));
        Assert.False(lineup.View.IsError);
    }

    [Fact]
    public void KeepsThePlayingChannelWhileTheListsAreReadAgainAndTheKeysAfterAFailure()
    {
        var server = new Server();
        var lineup = server.Open("ch-500");
        server.Clock.Flush();
        server.Before = _ => throw Problems.Of(500, "internal_error");
        lineup.Reload();
        Assert.Equal(("ch-501", "ch-499"), Beside(lineup));
        server.Clock.Advance(10_000);
        Assert.True(lineup.View.IsError);
        Assert.Equal(("ch-501", "ch-499"), Beside(lineup));
    }

    [Fact]
    public void AStarTurnedShowsAtOnceInTheChannelsItHolds()
    {
        var server = new Server();
        var lineup = server.Open("ch-500");
        server.Clock.Flush();
        var changes = 0;
        lineup.Changed += () => changes++;
        lineup.SetFavorite("ch-500", true);
        Assert.True(lineup.View.Channel?.Favorite);
        lineup.SetFavorite("ch-500", true);
        Assert.Equal(1, changes);
        Assert.Single(server.Asked);
    }

    [Fact]
    public void AnAnswerOfAnotherLineupIsNewsOnceAndAnOlderOneIsReadAgain()
    {
        var server = new Server();
        var (lineup, beside) = (server.Open("ch-500"), server.Open("ch-700"));
        server.Clock.Flush();
        server.Asked.Clear();
        // The stretch read on names a new lineup: the other one is read again, this one is fresh as it is.
        server.Said = "rev-2";
        lineup.Watch("ch-504");
        server.Clock.Flush();
        Assert.Equal(["ch-504", "ch-700"], server.Asked.Select(query => query.Around));

        // An answer that left before the news and names the old lineup is asked for again.
        server.Asked.Clear();
        var held = new TaskCompletionSource();
        server.Before = _ => server.Asked.Count == 1 ? held.Task : null;
        lineup.Watch("ch-508");
        server.Clock.Flush();
        server.Said = "rev-3";
        Assert.True(server.Revision.Push("rev-3"));
        server.Clock.Flush();
        held.SetResult();
        server.Clock.Flush();
        Assert.Equal("ch-509", lineup.View.Up?.Id);
        Assert.False(server.Revision.Push("rev-3"));
    }

    [Fact]
    public void AStoppedLineupHearsNothingMore()
    {
        var server = new Server();
        var lineup = server.Open("ch-500");
        server.Clock.Flush();
        lineup.Stop();
        server.Asked.Clear();
        server.Revision.Push("rev-2");
        lineup.Reload();
        server.Clock.Advance(120_000);
        Assert.Empty(server.Asked);
        Assert.Null(lineup.View.Channel);
    }

    [Fact]
    public void TheVerdictOfARevisionFollowsWhatWasHeardSinceTheReadLeft()
    {
        var revision = new TvLineupRevision();
        var moved = 0;
        revision.Moved += () => moved++;
        var early = revision.Ticket();
        // The first one heard is no news.
        Assert.Equal(LineupVerdict.Current, revision.Judge(early, "a"));
        Assert.Equal(LineupVerdict.Newer, revision.Judge(early, "b"));
        Assert.Equal(LineupVerdict.Older, revision.Judge(early, "a"));
        Assert.Equal(LineupVerdict.Current, revision.Judge(early, "b"));
        Assert.Equal(LineupVerdict.Current, revision.Judge(revision.Ticket(), null));
        Assert.Equal(1, moved);
    }
}
