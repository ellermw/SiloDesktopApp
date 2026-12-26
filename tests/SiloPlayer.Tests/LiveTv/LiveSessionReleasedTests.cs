using SiloPlayer.Core.Models.LiveTv;
using SiloPlayer.Core.Services.LiveTv;
using static SiloPlayer.Tests.LiveTv.LiveKit;

namespace SiloPlayer.Tests.LiveTv;

/// <summary>Ported from <c>liveSession.released.test.ts</c>: a change of channel that is refused, at once or after it was answered.</summary>
public sealed class LiveSessionReleasedTests
{
    private static LiveKit RefusingAfterFirst()
    {
        var kit = new LiveKit().On("ch-a");
        kit.OnStart = (_, _, _) => throw Problems.Of(503, "dependency_unavailable", retryAfter: 5);
        kit.Controller.Watch("ch-b");
        kit.Clock.Flush();
        return kit;
    }

    [Fact]
    public void NamesTheChannelToGoBackToAndGoesOnWithItsSessionWhenThatStillRuns()
    {
        var kit = RefusingAfterFirst();
        Assert.Equal("session-1", kit.Starts[1].Body.ReplaceSessionId);
        Assert.Equal(("ch-b", "ch-a"), (kit.Refused.ChannelId, kit.Refused.BackTo));
        kit.Controller.Watch("ch-a");
        kit.Clock.Flush();
        Assert.Equal(["session-1"], kit.Reads);
        Assert.Equal("session-1", kit.Playing.Session.Id);
        Assert.Equal(2, kit.Starts.Count);
        Assert.Empty(kit.Stops);
    }

    [Fact]
    public void StartsThatChannelAgainWhenTheServerHadToEndItsSessionForTheChange()
    {
        var kit = RefusingAfterFirst();
        kit.OnRead = id => Over(id);
        kit.OnStart = (channelId, _, _) => Task.FromResult(Session("session-new", channel: channelId));
        kit.Controller.Watch("ch-a");
        kit.Clock.Advance(10);
        Assert.Equal(["ch-a", "ch-b", "ch-a"], kit.StartedChannels);
        Assert.Equal("session-new", kit.Playing.Session.Id);
        Assert.Empty(kit.Seen.OfType<LiveEnded>());
    }

    [Fact]
    public void StillGoesBackWhenTheEndOfThatSessionIsHeardOfBeforeTheRefusal()
    {
        var kit = new LiveKit().On("ch-a");
        var answer = new TaskCompletionSource<TvPlaySession>();
        kit.OnStart = (_, _, _) => answer.Task;
        kit.Controller.Watch("ch-b");
        kit.Clock.Flush();
        kit.Controller.SessionEnded("session-1", "replaced");
        answer.SetException(Problems.Of(422, "tv_unsupported_source"));
        kit.Clock.Flush();
        Assert.Equal("ch-a", kit.Refused.BackTo);
        kit.OnStart = (channelId, _, _) => Task.FromResult(Session("session-new", channel: channelId));
        kit.On("ch-a");
        Assert.Null(kit.Starts[^1].Body.ReplaceSessionId);
    }

    [Fact]
    public void DoesNotKeepThatSessionForGoodWhenNobodyGoesBack()
    {
        var kit = RefusingAfterFirst();
        kit.Clock.Advance(3 * 60_000 + 1_000);
        Assert.Equal(["session-1"], kit.Stops);
    }

    /// <summary>On channel A with a picture; the change to B is answered <c>starting</c>, and <paramref name="next"/> is what its reads say.</summary>
    private static LiveKit Opening(Func<string, TvPlaySession> next)
    {
        var kit = new LiveKit().On("ch-a");
        kit.OnRead = id => Task.FromResult(id == "session-1" ? Session(id) : next(id));
        kit.OnStart = (channelId, _, _) => Task.FromResult(Session($"session-{kit.Starts.Count}", "starting", channel: channelId));
        kit.Controller.Watch("ch-b");
        kit.Clock.Flush();
        return kit;
    }

    [Fact]
    public void KeepsTheChannelThatWasPlayingAliveUntilTheNewOneIsReadyAndNotAfter()
    {
        var state = "starting";
        var kit = Opening(id => Session(id, state, channel: "ch-b"));
        kit.Clock.Advance(16_000);
        Assert.IsType<LiveStarting>(kit.Controller.State);
        Assert.Equal(1, kit.BeatsOf("session-1"));
        state = "ready";
        kit.Clock.Advance(1_000);
        Assert.Equal("ch-b", kit.Playing.ChannelId);
        kit.Clock.Advance(60_000);
        Assert.Equal(1, kit.BeatsOf("session-1"));
        Assert.Empty(kit.Stops);
    }

    public static TheoryData<string, string?, double?, LiveRefusal> LaterRefusals => new()
    {
        { "tv_stream_limit_reached", "conversion_off", null, new(LiveRefusalKind.StreamLimit, LiveStreamLimit.ConversionOff) },
        { "tv_stream_limit_reached", "a_code_of_a_newer_server", null, new(LiveRefusalKind.StreamLimit) },
        { "tv_unsupported_source", null, null, new(LiveRefusalKind.Unsupported) },
        { "dependency_unavailable", null, 90, new(LiveRefusalKind.Unavailable, RetryAtMs: FakeLiveClock.T0 + 91_000) },
    };

    [Theory]
    [MemberData(nameof(LaterRefusals))]
    public void TakesARefusalThatComesLaterAsItTakesARefusedStart(string type, string? code, double? retryAfter, LiveRefusal expected)
    {
        var kit = Opening(id => Session(id, "ended", "ingest_ended", "ch-b", new() { Type = type, Code = code, RetryAfterSeconds = retryAfter }));
        kit.Clock.Advance(1_000);
        Assert.Equal(new LiveRefused("ch-b", expected, "ch-a"), kit.Controller.State);
    }

    [Fact]
    public void SaysThatTheSourceIsFullWhenAStreamThatGoesFirstTookTheConnection()
    {
        var kit = Opening(id => Session(id, "ended", "outranked"));
        kit.Clock.Advance(1_000);
        Assert.Equal(new LiveRefusal(LiveRefusalKind.StreamLimit, LiveStreamLimit.Source), kit.Refused.Refusal);
    }

    [Fact]
    public void GivesTheUnfinishedOneUpWhenTheViewerTurnsBackAndGoesOnWithTheFirst()
    {
        var kit = Opening(id => Session(id, "starting"));
        kit.Controller.Watch("ch-a");
        kit.Clock.Flush();
        Assert.Equal(["session-2"], kit.Stops);
        Assert.Equal("session-1", kit.Playing.Session.Id);
        Assert.Equal(2, kit.Starts.Count);
    }

    [Fact]
    public void ReplacesTheOneThatWasPlayingAfterSeveralQuickPicksTooAndStopsTheUnfinishedOne()
    {
        var kit = Opening(id => Session(id, "starting"));
        kit.Controller.Watch("ch-c");
        kit.Controller.Watch("ch-d");
        // Not stopped before the server has the next start.
        Assert.Empty(kit.Stops);
        kit.Clock.Advance(400);
        Assert.Equal(["ch-a", "ch-b", "ch-d"], kit.StartedChannels);
        Assert.Equal("session-1", kit.Starts[2].Body.ReplaceSessionId);
        Assert.Equal(["session-2"], kit.Stops);

        var other = Opening(id => Session(id, "starting"));
        other.Controller.Watch("ch-c");
        other.Controller.Leave();
        other.Clock.Flush();
        Assert.Contains("session-2", other.Stops);
        Assert.Contains("session-1", other.Stops);
    }

    [Fact]
    public void GoesBackToTheOneThatWasPlayingWhenTheViewerWentOnToAThirdAndThatIsRefused()
    {
        var ended = false;
        var kit = Opening(id => ended ? Session(id, "ended", "unsupported_source") : Session(id, "starting"));
        kit.Clock.Advance(2_000);
        kit.Controller.Watch("ch-c");
        kit.Clock.Flush();
        Assert.Equal("session-1", kit.Starts[2].Body.ReplaceSessionId);
        ended = true;
        kit.Clock.Advance(1_000);
        Assert.Equal("ch-a", kit.Refused.BackTo);
    }

    [Fact]
    public void StaysOnOpeningWhenTheChannelTurnedBackToIsGivenUpMeanwhile()
    {
        var kit = new LiveKit().On("ch-a");
        kit.OnStart = (_, _, _) => new TaskCompletionSource<TvPlaySession>().Task;
        kit.Controller.Watch("ch-b");
        kit.Clock.Flush();
        kit.Controller.Watch("ch-a");
        kit.Controller.SessionEnded("session-1", "replaced");
        kit.Clock.Flush();
        Assert.Equal("ch-a", Assert.IsType<LiveStarting>(kit.Controller.State).ChannelId);
        kit.OnStart = (channelId, _, _) => Task.FromResult(Session("session-new", channel: channelId));
        kit.Clock.Advance(300);
        Assert.Equal(["ch-a", "ch-b", "ch-a"], kit.StartedChannels);
        Assert.Equal("session-new", kit.Playing.Session.Id);
        Assert.Empty(kit.Seen.OfType<LiveEnded>());
    }
}
