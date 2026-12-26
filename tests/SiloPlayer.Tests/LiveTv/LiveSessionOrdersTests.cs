using SiloPlayer.Core.Models.LiveTv;
using SiloPlayer.Core.Services.LiveTv;
using static SiloPlayer.Tests.LiveTv.LiveKit;

namespace SiloPlayer.Tests.LiveTv;

/// <summary>Ported from <c>liveSession.orders.test.ts</c>: answers and ends that arrive in another order than they were asked for.</summary>
public sealed class LiveSessionOrdersTests
{
    /// <summary>On channel A with a picture. <c>Answers</c> are what the next starts get, in order, and <c>Records</c> what a read of a session says.</summary>
    private sealed class Setup
    {
        public Queue<Func<Task<TvPlaySession>>> Answers { get; } = new();
        public Dictionary<string, TvPlaySession> Records { get; } = [];
        public LiveKit Kit { get; } = new();

        public Setup()
        {
            Kit.OnRead = id => Task.FromResult(Records.GetValueOrDefault(id) ?? Session(id));
            Kit.OnStart = (channelId, _, _) => Answers.TryDequeue(out var answer) ? answer() : Task.FromResult(Session($"session-{Kit.Starts.Count}", channel: channelId));
            Kit.On("ch-a");
        }

        public void NoAnswer() => Answers.Enqueue(() => new TaskCompletionSource<TvPlaySession>().Task);
        public void Refuses(Exception error) => Answers.Enqueue(() => Task.FromException<TvPlaySession>(error));
        /// <summary>The next start is answered with a session that is not ready yet.</summary>
        public void Opens(string id)
        {
            Records[id] = Session(id, "starting");
            Answers.Enqueue(() => Task.FromResult(Session(id, "starting")));
        }
    }

    /// <summary>Gone back to A before the change away from it was answered. Its new session is <c>a2</c>, not ready yet; the one it had was ended for the change.</summary>
    private static Setup BackOnA()
    {
        var setup = new Setup();
        setup.NoAnswer();
        setup.Kit.Controller.Watch("ch-b");
        setup.Kit.Clock.Advance(1_000);
        setup.Records["session-1"] = Session("session-1", "ended", "replaced");
        setup.Opens("a2");
        setup.Kit.Controller.Watch("ch-a");
        setup.Kit.Clock.Advance(500);
        Assert.Equal("ch-a", Assert.IsType<LiveStarting>(setup.Kit.Controller.State).ChannelId);
        return setup;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void GoesOnOpeningWhenTheEndOfItsOldSessionIsHeardOfLate(bool fromEvent)
    {
        var setup = BackOnA();
        var kit = setup.Kit;
        if (fromEvent) kit.Controller.SessionEnded("session-1", "replaced");
        else kit.OnBeat = id => id == "session-1" ? throw Problems.Of(410, "tv_session_ended") : Task.FromResult(Session(id, "starting"));
        kit.Clock.Advance(16_000);
        setup.Records["a2"] = Session("a2");
        kit.Clock.Advance(1_000);
        Assert.Equal("a2", kit.Playing.Session.Id);
        Assert.Empty(kit.Seen.OfType<LiveEnded>());
    }

    [Fact]
    public void GoesOnWithTheSessionItHadWhenItsNewStartIsRefusedAndThatOneStillRuns()
    {
        var setup = BackOnA();
        setup.Records["session-1"] = Session("session-1");
        setup.Records["a2"] = Session("a2", "ended", "ingest_ended", refusal: new() { Type = "tv_stream_limit_reached", Code = "server" });
        setup.Kit.Clock.Advance(1_000);
        Assert.Equal("session-1", setup.Kit.Playing.Session.Id);
        Assert.Equal(3, setup.Kit.Starts.Count);
    }

    /// <summary>A plays, B is not ready yet, and C is refused before the server has looked at B.</summary>
    private static Setup RefusedPastB()
    {
        var setup = new Setup();
        setup.Opens("b1");
        setup.Kit.Controller.Watch("ch-b");
        setup.Kit.Clock.Advance(2_000);
        setup.Refuses(Problems.Of(503, "dependency_unavailable"));
        setup.Kit.Controller.Watch("ch-c");
        setup.Kit.Clock.Flush();
        Assert.Equal("ch-a", setup.Kit.Refused.BackTo);
        return setup;
    }

    [Fact]
    public void AStartMovedOnFromIsStoppedOnceTheNextOneIsRefused()
    {
        var kit = RefusedPastB().Kit;
        Assert.Equal(["b1"], kit.Stops);
        kit.Controller.Watch("ch-a");
        kit.Clock.Flush();
        Assert.Equal("session-1", kit.Playing.Session.Id);
    }

    [Fact]
    public void TheChannelGoneBackToIsStartedAgainWhenAnEarlierStartEndedIt()
    {
        var setup = RefusedPastB();
        setup.Kit.Controller.Watch("ch-a");
        setup.Kit.Clock.Flush();
        setup.Records["session-1"] = Session("session-1", "ended", "replaced");
        setup.Kit.Controller.SessionEnded("session-1", "replaced");
        setup.Kit.Clock.Flush();
        Assert.Equal("ch-a", setup.Kit.Playing.ChannelId);
        Assert.Empty(setup.Kit.Seen.OfType<LiveEnded>());
    }

    [Fact]
    public void AnEarlierStartHasNoSayTenSecondsAfterTheViewersLastChange()
    {
        var kit = RefusedPastB().Kit;
        kit.Controller.Watch("ch-a");
        kit.Clock.Advance(10_001);
        kit.Controller.SessionEnded("session-1", "replaced");
        kit.Clock.Flush();
        Assert.Equal(new LiveEnded("ch-a", "replaced"), kit.Controller.State);
        Assert.Equal(3, kit.Starts.Count);
    }

    [Fact]
    public void TheChannelPickedLastIsStartedAgainThreeTimesAndNoMore()
    {
        var kit = new Setup().Kit;
        kit.On("ch-b");
        for (var id = 2; id <= 5; id++)
        {
            Assert.Equal($"session-{id}", kit.Playing.Session.Id);
            kit.Controller.SessionEnded($"session-{id}", "replaced");
            kit.Clock.Flush();
        }
        Assert.Equal(new LiveEnded("ch-b", "replaced"), kit.Controller.State);
        Assert.Equal(5, kit.Starts.Count);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AChannelEndedByAnEarlierStartThatReachedTheServerLaterIsStartedAgain(bool atOnce)
    {
        var setup = new Setup();
        setup.NoAnswer();
        setup.Kit.Controller.Watch("ch-b");
        setup.Kit.Clock.Advance(1_000);
        if (atOnce) setup.Answers.Enqueue(() => Over("c1"));
        else setup.Opens("c1");
        setup.Kit.Controller.Watch("ch-c");
        setup.Kit.Clock.Flush();
        setup.Records["c1"] = Session("c1", "ended", "replaced");
        setup.Kit.Clock.Advance(1_000);
        Assert.Equal("ch-c", setup.Kit.Playing.ChannelId);
        Assert.Equal(["ch-a", "ch-b", "ch-c", "ch-c"], setup.Kit.StartedChannels);
        Assert.Empty(setup.Kit.Seen.OfType<LiveRefused>());
    }

    [Fact]
    public void LoadsAChannelOnceWhenAnEventHasItReadAgainWhileAReadIsOnItsWay()
    {
        var setup = new Setup();
        var kit = setup.Kit;
        setup.Opens("b1");
        kit.Controller.Watch("ch-b");
        kit.Clock.Flush();
        var reads = new List<TaskCompletionSource<TvPlaySession>>();
        kit.OnRead = _ =>
        {
            reads.Add(new());
            return reads[^1].Task;
        };
        kit.Clock.Advance(1_000);
        kit.Controller.SessionEnded("b1", "expired");
        kit.Clock.Flush();
        foreach (var read in reads) read.SetResult(Session("b1"));
        kit.Clock.Advance(5_000);
        Assert.Equal(2, reads.Count);
        Assert.Single(kit.Seen.OfType<LivePlaying>().Where(state => state.ChannelId == "ch-b").Select(state => state.LoadKey).Distinct());
    }

    [Fact]
    public void DoesNotStartARefusedChannelAgainOnceTheViewerIsOnAnother()
    {
        var kit = new LiveKit { OnStart = (_, _, _) => throw Problems.Of(503, "dependency_unavailable") };
        kit.Controller.Watch("ch-a");
        kit.Clock.Flush();
        kit.Controller.Unsettled("ch-b");
        kit.Clock.Advance(2 * 60_000);
        Assert.Single(kit.Starts);
        // Back on it, it is a new watch.
        kit.Controller.Watch("ch-a");
        kit.Clock.Flush();
        Assert.Equal(2, kit.Starts.Count);
    }

    [Fact]
    public void NorWhileTheEndedSessionOfTheChannelGoneBackToIsRemembered()
    {
        var setup = new Setup();
        var kit = setup.Kit;
        setup.Opens("b1");
        kit.Controller.Watch("ch-b");
        kit.Clock.Flush();
        kit.Controller.SessionEnded("session-1", "replaced");
        setup.Records["b1"] = Session("b1", "ended", "unsupported_source");
        kit.Clock.Advance(1_000);
        Assert.Equal("ch-a", kit.Refused.BackTo);
        setup.Refuses(Problems.Of(503, "dependency_unavailable"));
        kit.Controller.Watch("ch-a");
        kit.Clock.Flush();
        kit.Controller.Unsettled("ch-c");
        kit.Clock.Advance(2 * 60_000);
        Assert.Equal(3, kit.Starts.Count);
    }
}
