using System.Text.Json;
using SiloPlayer.Core.Models.LiveTv;

namespace SiloPlayer.Tests.LiveTv;

/// <summary>A channel's captions: when there is a button, what it and the C key do, and how long the choice lasts.</summary>
public sealed class LiveCaptionTests
{
    /// <summary>A player of channels whose streams carry these services, by channel.</summary>
    private static ChannelKit Kit(Dictionary<string, List<string>?> services)
    {
        var kit = new ChannelKit();
        var channels = new Dictionary<string, string>();
        TvPlaySession With(string id) => kit.Session(id, channels[id]) with { Inventory = new() { Captions = services.GetValueOrDefault(channels[id]) } };
        kit.OnStart = (channel, _) =>
        {
            var id = $"s{kit.Starts.Count}";
            channels[id] = channel;
            return Task.FromResult(With(id));
        };
        kit.OnRead = id => Task.FromResult(With(id));
        kit.OnBeat = id => Task.FromResult(With(id));
        return kit;
    }

    private static JsonElement[] Buttons(ChannelKit kit) => [.. kit.Hud.GetProperty("buttons").EnumerateArray()];
    private static string? Icon(ChannelKit kit) => Buttons(kit) is [var button, ..] ? button.GetProperty("icon").GetString() : null;
    /// <summary>What the controls were last told; null when they were told nothing.</summary>
    private static string? Drawn(ChannelKit kit) => kit.Screen.Carried.GetValueOrDefault("osc-live-captions");

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void WithoutAServiceMpvReadsThereIsNoButtonAndTheKeyDoesNothing(bool digital)
    {
        var kit = Kit(new() { ["a"] = digital ? ["SERVICE1", "SERVICE2"] : null }).On("a");
        Assert.Empty(Buttons(kit));
        kit.Player.PressExtra("captions");
        Assert.Empty(Buttons(kit));
        Assert.Null(Drawn(kit));
    }

    [Fact]
    public void TheButtonTurnsThemOnAndOff()
    {
        var kit = Kit(new() { ["a"] = ["CC1", "SERVICE1"] }).On("a");
        // Off at first.
        Assert.Equal("captions-off", Icon(kit));
        Assert.Null(Drawn(kit));
        kit.Player.PressExtra("captions");
        Assert.Equal("captions", Icon(kit));
        Assert.True(Assert.Single(Buttons(kit)).GetProperty("on").GetBoolean());
        Assert.Equal("true", Drawn(kit));
        kit.Player.PressExtra("captions");
        Assert.Equal("captions-off", Icon(kit));
        Assert.Equal("false", Drawn(kit));
    }

    [Fact]
    public void CaptionHistoryUsesTheRelayTimelineRatherThanTheBarSpan()
    {
        var kit = Kit(new() { ["a"] = ["CC1"] });
        kit.Rewind = 120;
        kit.On("a");
        kit.Last.Window = new(110, 230, 2, 30, true);
        kit.Screen.Position = 225;
        kit.Player.PressExtra("captions");
        Assert.Equal(90, kit.Bar.GetProperty("span").GetDouble());
        Assert.Equal(110, kit.Bar.GetProperty("retained_start").GetDouble());
        kit.Player.SeekBehind(double.PositiveInfinity);
        Assert.Equal(112, kit.Screen.Position);
    }

    [Fact]
    public void AnotherPartsButtonStandsBesideIt()
    {
        var kit = Kit(new() { ["a"] = ["CC1"] }).On("a");
        kit.Player.SetExtraButtons([new("info", "info")]);
        Assert.Equal(["captions", "info"], Buttons(kit).Select(button => button.GetProperty("id").GetString()));
    }

    [Fact]
    public void TheChoiceStaysFromChannelToChannelUntilTheViewerLeaves()
    {
        var services = new Dictionary<string, List<string>?> { ["a"] = ["CC1"], ["c"] = ["CC1"] };
        var kit = Kit(services).On("a");
        kit.Player.PressExtra("captions");

        kit.Player.Pick("b");
        // Nothing of the last channel's is drawn while the next one opens.
        Assert.Equal("false", Drawn(kit));
        kit.Show();
        Assert.Empty(Buttons(kit));
        Assert.Equal("false", Drawn(kit));

        kit.Player.Pick("c");
        kit.Show();
        Assert.Equal("captions", Icon(kit));
        Assert.Equal("true", Drawn(kit));

        // The next time is a new one.
        Assert.Equal("captions-off", Icon(Kit(services).On("a")));
    }

    [Fact]
    public void CaptionsTheServerFindsLaterAreDrawnAtOnceAndTheirButtonComesWithTheControls()
    {
        var services = new Dictionary<string, List<string>?> { ["a"] = ["CC1"], ["b"] = [] };
        var kit = Kit(services).On("a");
        kit.Player.PressExtra("captions");
        kit.Player.Pick("b");
        kit.Show();
        Assert.Empty(Buttons(kit));

        services["b"] = ["CC1"];
        kit.Clock.Advance(15_000);
        kit.Clock.Flush();
        Assert.Equal("true", Drawn(kit));
        // The volume would move under the pointer.
        Assert.Empty(Buttons(kit));
        kit.Player.SetControlsShown(false);
        kit.Player.SetControlsShown(true);
        Assert.Equal("captions", Icon(kit));
    }

    [Fact]
    public void WithdrawalDisablesTheSlotUntilTheControlsCycleButKeepsTheChoice()
    {
        var services = new Dictionary<string, List<string>?> { ["a"] = ["CC1"] };
        var kit = Kit(services).On("a");
        kit.Player.SetControlsShown(true);
        kit.Player.PressExtra("captions");
        services["a"] = [];
        kit.Clock.Advance(15_000);
        kit.Clock.Flush();
        var button = Assert.Single(Buttons(kit));
        Assert.False(button.GetProperty("enabled").GetBoolean());
        Assert.False(button.GetProperty("on").GetBoolean());
        Assert.Equal("captions-off", Icon(kit));
        Assert.Equal("false", Drawn(kit));
        kit.Player.PressExtra("captions");
        kit.Player.SetControlsShown(false);
        kit.Player.SetControlsShown(true);
        Assert.Empty(Buttons(kit));
        services["a"] = ["CC1"];
        kit.Clock.Advance(15_000);
        kit.Clock.Flush();
        Assert.Equal("true", Drawn(kit));
    }

    [Fact]
    public void TheKeyWorksBeforeTheButtonIsThereAndBringsIt()
    {
        var services = new Dictionary<string, List<string>?> { ["a"] = [] };
        var kit = Kit(services).On("a");
        services["a"] = ["CC1"];
        kit.Clock.Advance(15_000);
        kit.Clock.Flush();
        Assert.Empty(Buttons(kit));
        kit.Player.PressExtra("captions");
        Assert.Equal("captions", Icon(kit));
        Assert.Equal("true", Drawn(kit));
    }

    [Fact]
    public void ThereIsNothingToTurnOnUnderTheCover()
    {
        var kit = Kit(new() { ["a"] = ["CC1"] });
        kit.Player.Start("a");
        kit.Clock.Flush();
        kit.Player.PressExtra("captions");
        kit.Show();
        Assert.Equal("captions-off", Icon(kit));
        Assert.Null(Drawn(kit));
    }
}
