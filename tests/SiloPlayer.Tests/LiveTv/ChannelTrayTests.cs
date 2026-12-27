using SiloPlayer.Core.Models.LiveTv;
using SiloPlayer.Core.Services.LiveTv;
using SiloPlayer.Core.Services.Tv;
using SiloPlayer.Services.LiveTv;

namespace SiloPlayer.Tests.LiveTv;

/// <summary>How the player and its channel list work together: what opens and closes the list, and what the controls are told.</summary>
public sealed class ChannelTrayTests
{
    private sealed class Tray : ITvChannelTray
    {
        public List<string> Asked { get; } = [];
        public bool IsOpen { get; private set; }

        public void Toggle(LiveChannelPlayback channel)
        {
            Asked.Add("toggle");
            Stand(channel, !IsOpen);
        }

        public void Type(LiveChannelPlayback channel, string digit)
        {
            Asked.Add("type " + digit);
            Stand(channel, true);
        }

        public void Close()
        {
            Asked.Add("close");
            if (IsOpen) Stand(_channel!, false);
        }

        private LiveChannelPlayback? _channel;

        private void Stand(LiveChannelPlayback channel, bool open)
        {
            (_channel, IsOpen) = (channel, open);
            channel.SetBrowsing(open, open ? .4667 : 0);
        }
    }

    [Fact]
    public void TheControlsAreToldWhatTheListTakesAndThatItGaveItBack()
    {
        var tray = new Tray();
        var kit = new ChannelKit { Tray = tray }.On("a");
        Assert.True(kit.Hud.GetProperty("channels").GetBoolean());
        Assert.DoesNotContain("osc-live-browsing", kit.Screen.Messages);
        kit.Player.ToggleList();
        Assert.Equal("true 0.4667 0", kit.Screen.Carried["osc-live-browsing"]);
        // The window was made narrower: said again, once.
        kit.Player.SetBrowsing(true, .5);
        kit.Player.SetBrowsing(true, .5);
        Assert.Equal("true 0.5 0", kit.Screen.Carried["osc-live-browsing"]);
        Assert.Equal(2, kit.Screen.Messages.Count(message => message == "osc-live-browsing"));
        kit.Player.ToggleList();
        Assert.Equal("false", kit.Screen.Carried["osc-live-browsing"]);
        Assert.False(tray.IsOpen);
        Assert.False(kit.Covered);
    }

    [Fact]
    public void ADigitOpensTheListOnlyWhereThereAreChannelsToList()
    {
        var tray = new Tray();
        var kit = new ChannelKit { Tray = tray };
        kit.Player.Start("a");
        kit.Player.TypeNumber("5");
        Assert.DoesNotContain("type 5", tray.Asked);
        kit.Show();
        kit.Player.TypeNumber("5");
        kit.Player.TypeNumber("1");
        foreach (var no in new[] { "", "12", "x", "\u0663" }) kit.Player.TypeNumber(no);
        Assert.Equal(["type 5", "type 1"], tray.Asked.Where(asked => asked.StartsWith("type", StringComparison.Ordinal)));

        var empty = new ChannelKit { Tray = new Tray() };
        empty.Lineup.Clear();
        empty.Player.Start("a");
        empty.Show();
        empty.Player.TypeNumber("5");
        Assert.DoesNotContain("type 5", ((Tray)empty.Tray!).Asked);
    }

    [Fact]
    public void AnotherChannelAndLeavingCloseTheList()
    {
        var tray = new Tray();
        var kit = new ChannelKit { Tray = tray }.On("a");
        kit.Player.ToggleList();
        // The picture goes on under an open list: nothing of the channel changed.
        kit.Play(5);
        Assert.True(tray.IsOpen);
        kit.Player.Pick("b");
        Assert.False(tray.IsOpen);
        Assert.Equal("false", kit.Screen.Carried["osc-live-browsing"]);
        kit.Show();
        kit.Player.ToggleList();
        Assert.True(tray.IsOpen);
        _ = kit.Player.StopAsync();
        Assert.False(tray.IsOpen);
        kit.Player.TypeNumber("5");
        Assert.DoesNotContain("type 5", tray.Asked);
    }

    [Fact]
    public void ARefusedChangeThatGoesBackClosesAListOpenedMeanwhile()
    {
        var tray = new Tray();
        var kit = new ChannelKit { Tray = tray }.On("a");
        var answer = new TaskCompletionSource<TvPlaySession>();
        kit.OnStart = (channel, _) => channel == "b" ? answer.Task : Task.FromResult(kit.Session("s9", channel));
        kit.Player.Pick("b");
        kit.Clock.Flush();
        kit.Player.ToggleList();
        Assert.True(tray.IsOpen);
        answer.SetException(Problems.Of(409, "tv_stream_limit_reached"));
        kit.Clock.Flush();
        Assert.Equal("a", kit.Player.ChannelId);
        Assert.False(tray.IsOpen);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void WholeLineupPicksReplaceThePlayingCollectionOnlyOnSuccess(bool search)
    {
        var server = new ChannelListServer { Channels = [new("a", "Movies", "1"), new("b", "Garden", "6")], HasProgram = _ => true };
        server.Collections["movies"] = ("Movies", ["a"]);
        using var list = new ChannelListKit(server, "a");
        list.Model.ChooseGroup("collection:movies");
        server.H.Pump();
        var kit = new ChannelKit();
        Assert.Equal("movies", list.Model.PickBrowse.CollectionId);
        kit.Player.Start("a", browse: list.Model.PickBrowse);
        kit.Show();
        list.Model.Picked += id => kit.Player.Pick(id, list.Model.PickBrowse);
        if (search)
        {
            list.Search("garden");
            Assert.True(list.Model.EnterInSearch());
        }
        else
        {
            list.Type("6");
            server.H.Advance(.3);
            Assert.Contains("from_number=6", list.Asked);
            list.Model.Pick(Assert.Single(list.View.Rows, row => row.Channel.Number == "6"));
        }
        Assert.Equal(["b"], list.Picked);
        Assert.Equal("movies", kit.Player.Browse.CollectionId);
        kit.Show();
        Assert.Equal("b", kit.Player.ChannelId);
        var reopened = LiveBrowse.Parse(kit.Player.GuideAddress.ToString()).Restore(new() { CollectionId = "movies" });
        Assert.True(reopened.ShowsAll);
        Assert.Empty(reopened.Search);
    }

    [Fact]
    public void TheListIsGivenTheChannelsGroupAndTheWayToTheGuide()
    {
        var asked = new List<string>();
        var kit = new ChannelKit { ShowInGuide = (id, at) => asked.Add($"{id} {at:HH:mm}") };
        kit.Lineup[0] = kit.Lineup[0] with { Group = "Sweden" };
        kit.Player.Start("a");
        // Not before the channel is known: the list asks by itself then.
        Assert.Null(kit.Player.ChannelGroup);
        kit.Show();
        Assert.Equal("Sweden", kit.Player.ChannelGroup);
        kit.Player.Pick("b");
        kit.Show();
        Assert.Equal("", kit.Player.ChannelGroup);
        Assert.True(kit.Player.CanShowInGuide);
        kit.Player.ShowInGuide("c", new(2026, 1, 2, 21, 0, 0, TimeSpan.Zero));
        Assert.Equal(["c 21:00"], asked);
        Assert.False(new ChannelKit().Player.CanShowInGuide);
    }
}
