using SiloPlayer.Core.Models.LiveTv;
using SiloPlayer.Core.Services.LiveTv;

namespace SiloPlayer.Tests.LiveTv;

/// <summary>The rules of the WebUI's watch page for channel up and down (<c>TVWatch.tsx</c>, <c>TVWatch.lineup.test.tsx</c>).</summary>
public sealed class ChannelSwitchingTests
{
    private sealed class Kit
    {
        public ChannelLineupTests.Server Server { get; }
        public ChannelSwitching Switching { get; }
        public List<string> Went { get; } = [];
        public string Channel { get; private set; } = "";
        /// <summary>The next channel does not become the one the viewer is on.</summary>
        public bool Stuck { get; set; }

        public Kit(int channels = 1_000)
        {
            Server = new(channels);
            Switching = new(Server.Clock, new(Server.Clock, Server.Read, Server.Revision), new(Server.Clock, Server.Read, Server.Revision), (channel, by) =>
            {
                Went.Add(channel.Id);
                if (!Stuck) On(channel.Id, by);
            });
        }

        public Kit On(string channelId, ChannelMove by = ChannelMove.Pick)
        {
            Channel = channelId;
            Switching.On(channelId, by);
            return this;
        }

        public Kit Plays()
        {
            Server.Clock.Flush();
            Assert.Null(Switching.On(new LivePlaying(Channel, LiveKit.Session("s"), "s:1")));
            return this;
        }

        /// <summary>The channel is refused, and the caller goes back as it is told.</summary>
        public ChannelReturn? Refused(LiveRefusalKind kind = LiveRefusalKind.Error, string? backTo = null)
        {
            var back = Switching.On(new LiveRefused(Channel, new(kind), backTo));
            if (back != null) On(back.BackTo, ChannelMove.Return);
            Server.Clock.Flush();
            return back;
        }
    }

    [Fact]
    public void StepsPressedBeforeTheLineupIsKnownWaitAndEachGoesOnFromTheLast()
    {
        var kit = new Kit().On("ch-500");
        for (var i = 0; i < 3; i++) kit.Switching.Press(ChannelStep.Up);
        kit.Switching.Press(ChannelStep.Down);
        Assert.Empty(kit.Went);
        kit.Server.Clock.Flush();
        Assert.Equal(["ch-501", "ch-502", "ch-503", "ch-502"], kit.Went);
    }

    [Fact]
    public void AStepWithNowhereToGoIsForgotten()
    {
        var kit = new Kit(1).On("ch-1");
        kit.Server.Clock.Flush();
        Assert.Null(kit.Switching.Up);
        kit.Switching.Press(ChannelStep.Up);
        kit.Server.Channels = ChannelLineupTests.Server.Numbered(5);
        kit.Switching.Reload();
        kit.Server.Clock.Flush();
        Assert.Empty(kit.Went);
        Assert.Equal("ch-2", kit.Switching.Up?.Id);
    }

    [Fact]
    public void AStepThatGoesNowhereDoesNotRunInALoop()
    {
        var kit = new Kit { Stuck = true }.On("ch-500");
        kit.Switching.Press(ChannelStep.Up);
        kit.Switching.Press(ChannelStep.Up);
        kit.Server.Clock.Flush();
        Assert.Equal(["ch-501"], kit.Went);
    }

    [Fact]
    public void AHeldKeyGoesAsFastAsItCanFollowAndLeavesNothingBehind()
    {
        var kit = new Kit().On("ch-500");
        for (var i = 0; i < 30; i++)
        {
            kit.Switching.Press(ChannelStep.Up, held: i > 0);
            kit.Server.Clock.Advance(33);
        }
        // About one in three repeats of a second's worth.
        Assert.InRange(kit.Went.Count, 8, 13);
        var went = kit.Went.Count;
        kit.Server.Clock.Advance(5_000);
        Assert.Equal(went, kit.Went.Count);
    }

    [Fact]
    public void APickForgetsTheStepsThatWaited()
    {
        var kit = new Kit().On("ch-500");
        kit.Switching.Press(ChannelStep.Up);
        kit.On("ch-900");
        kit.Server.Clock.Flush();
        Assert.Empty(kit.Went);
    }

    [Fact]
    public void ARefusedStepGoesBackToThePictureAndTheKeysCountFromTheRefusedChannel()
    {
        var kit = new Kit().On("ch-500").Plays();
        kit.Switching.Press(ChannelStep.Up);
        var back = kit.Refused(LiveRefusalKind.Unsupported);
        Assert.Equal(("ch-500", "ch-501", "Channel 501"), (back?.BackTo, back?.AskedForId, back?.AskedFor?.Name));
        Assert.Equal("ch-500", kit.Channel);
        kit.Plays();
        Assert.Equal("ch-502", kit.Switching.Up?.Id);
        // Down from the refused one is the channel playing: passed over.
        Assert.Equal("ch-499", kit.Switching.Down?.Id);
        // Two dead channels in a row are not the end of the lineup either.
        kit.Switching.Press(ChannelStep.Up);
        kit.Refused();
        kit.Plays();
        Assert.Equal("ch-503", kit.Switching.Up?.Id);
    }

    [Fact]
    public void TheKeysCountFromThePictureAgainAfterAMinuteOrOnceAnotherChannelPlays()
    {
        var kit = new Kit().On("ch-500").Plays();
        kit.Switching.Press(ChannelStep.Up);
        kit.Refused();
        kit.Plays();
        kit.Server.Clock.Advance(59_000);
        Assert.Equal("ch-502", kit.Switching.Up?.Id);
        kit.Server.Clock.Advance(1_100);
        Assert.Equal("ch-501", kit.Switching.Up?.Id);

        kit.Switching.Press(ChannelStep.Up);
        kit.Refused();
        kit.Plays();
        kit.Switching.Press(ChannelStep.Up);
        kit.Plays();
        Assert.Equal(("ch-502", "ch-503", "ch-501"), (kit.Channel, kit.Switching.Up?.Id, kit.Switching.Down?.Id));
    }

    [Fact]
    public void ARefusedPickLeavesTheKeysWhereThePictureIs()
    {
        var kit = new Kit().On("ch-500").Plays();
        kit.On("ch-900");
        Assert.Equal("ch-500", kit.Refused()?.BackTo);
        Assert.Equal("ch-501", kit.Switching.Up?.Id);
    }

    [Fact]
    public void ThereIsNothingToGoBackToWithTheServerOutOfReachOrWithoutAPicture()
    {
        var kit = new Kit().On("ch-500").Plays();
        kit.On("ch-900");
        Assert.Null(kit.Refused(LiveRefusalKind.Unreachable, "ch-500"));
        Assert.Equal("ch-900", kit.Channel);

        var first = new Kit().On("ch-500");
        Assert.Null(first.Refused());
        // A picture that had stopped by the time the viewer left it is not one either, unless the session still names it.
        var ended = new Kit().On("ch-500").Plays();
        ended.Switching.On(new LiveEnded("ch-500", "stopped"));
        ended.On("ch-900");
        Assert.Null(ended.Refused());
        Assert.Equal("ch-500", ended.Refused(backTo: "ch-500")?.BackTo);
    }

    [Fact]
    public void WhatASessionSaysOfAnotherChannelIsPast()
    {
        var kit = new Kit().On("ch-500").Plays();
        kit.On("ch-900");
        Assert.Null(kit.Switching.On(new LiveRefused("ch-500", new(LiveRefusalKind.Error), "ch-1")));
        Assert.Null(kit.Switching.On(new LiveIdle()));
        Assert.Equal("ch-500", kit.Switching.PictureOn);
        kit.Switching.Stop();
        Assert.Null(kit.Switching.Up);
        kit.Switching.Press(ChannelStep.Up);
        kit.Server.Clock.Advance(120_000);
        Assert.Empty(kit.Went);
    }
}
