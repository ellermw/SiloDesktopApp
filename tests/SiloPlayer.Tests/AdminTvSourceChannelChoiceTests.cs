using System.Text.Json.Nodes;
using SiloPlayer.Core.Models.Admin;
using SiloPlayer.Core.Services.Admin;

namespace SiloPlayer.Tests;

/// <summary>What is chosen of a source's channels, and what a list of them is narrowed to (WebUI <c>liveChannels.test.tsx</c>).</summary>
public sealed class AdminTvSourceChannelChoiceTests
{
    private static readonly AdminTvSourceChannel[] Rows = [.. Enumerable.Range(1, 6).Select(index => new AdminTvSourceChannel { ChannelId = $"ch-{index}" })];
    private static readonly AdminTvSourceChannel[] Later = [.. Enumerable.Range(7, 3).Select(index => new AdminTvSourceChannel { ChannelId = $"ch-{index}" })];

    [Fact]
    public void ShiftTakesEveryRowFromTheLastOneOnThePage()
    {
        var choice = new AdminTvSourceChannelChoice();
        choice.ChooseRow(Rows, "ch-5", true, extend: false);
        choice.ChooseRow(Rows, "ch-3", true, extend: true);
        Assert.Equal(["ch-5", "ch-3", "ch-4"], choice.Ids);
        // The range starts at the row ticked on its own, not where the last range ended.
        choice.ChooseRow(Rows, "ch-6", false, extend: true);
        Assert.Equal(["ch-3", "ch-4"], choice.Ids);
        // On another page there is no range to take from it.
        choice.ChooseRow(Later, "ch-8", true, extend: true);
        Assert.Equal(["ch-3", "ch-4", "ch-8"], choice.Ids);
        Assert.Equal((2, 1), (choice.CountOn(Rows), choice.CountOn(Later)));
        choice.ChooseRow(Rows, "ch-9", true, extend: false);
        Assert.Equal(3, choice.Count);
    }

    [Fact]
    public void LettingGoOfPartOfAWholeChoiceLeavesTheRestOfThePage()
    {
        var choice = new AdminTvSourceChannelChoice();
        choice.Choose(Later, Later, true);
        choice.ChooseWhole(new(Group: "News"));
        Assert.True(choice.Contains("anything"));
        Assert.Equal((0, 6), (choice.Count, choice.CountOn(Rows)));
        choice.ChooseRow(Rows, "ch-2", false, extend: false);
        Assert.False(choice.IsWhole);
        Assert.Equal(["ch-1", "ch-3", "ch-4", "ch-5", "ch-6"], choice.Ids);
    }

    [Fact]
    public void OnlyWhatWasSentIsLetGoOf()
    {
        var (news, sports) = (new AdminTvSourceChannelFilter(Group: "News"), new AdminTvSourceChannelFilter(Group: "Sports"));
        var choice = new AdminTvSourceChannelChoice();
        choice.ChooseWhole(news);
        // Made while the switch of the sports ran.
        Assert.False(choice.LetGoOfWhole(sports));
        Assert.True(choice.IsWhole);
        Assert.True(choice.LetGoOfWhole(news));
        choice.Choose(Rows, Rows[..3], true);
        choice.LetGo(["ch-1", "ch-3"]);
        Assert.Equal(["ch-2"], choice.Ids);
        choice.Clear();
        Assert.Equal((0, false), (choice.Count, choice.Contains("ch-2")));
    }

    [Theory]
    [InlineData(AdminTvSourceChannelState.All, "", "{}")]
    [InlineData(AdminTvSourceChannelState.On, "enabled=true", """{"enabled":true}""")]
    [InlineData(AdminTvSourceChannelState.Off, "enabled=false", """{"enabled":false}""")]
    [InlineData(AdminTvSourceChannelState.WithGuide, "matched=true", """{"matched":true}""")]
    [InlineData(AdminTvSourceChannelState.NoGuide, "matched=false", """{"matched":false}""")]
    [InlineData(AdminTvSourceChannelState.ByName, "match=name", """{"match":"name"}""")]
    [InlineData(AdminTvSourceChannelState.SharedGuide, "match=shared_guide_id", """{"match":"shared_guide_id"}""")]
    [InlineData(AdminTvSourceChannelState.Gone, "present=false", """{"present":false}""")]
    [InlineData(AdminTvSourceChannelState.Unplayable, "playable=false", """{"playable":false}""")]
    public void AStateIsTextInAQueryAndABooleanInASwitch(AdminTvSourceChannelState state, string query, string json)
    {
        var filter = new AdminTvSourceChannelFilter(state);
        Assert.Equal(query, string.Join('&', filter.ToQuery().Select(pair => pair.Key + "=" + pair.Value)));
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(json), filter.ToJson()), filter.ToJson().ToJsonString());
        var narrowed = filter with { Search = "one", Group = "News" };
        Assert.Equal(("one", "News"), ((string?)narrowed.ToJson()["q"], (string?)narrowed.ToJson()["group"]));
        Assert.NotEqual(filter, narrowed);
    }

    [Fact]
    public void AChannelJustMatchedStaysOnlyWhereItsGuideStillBelongs()
    {
        AdminTvSourceChannel With(string match) => new() { Guide = new() { Match = match } };
        bool Keeps(AdminTvSourceChannelState state, string match) => new AdminTvSourceChannelFilter(state).KeepsGuideOf(With(match));
        Assert.False(Keeps(AdminTvSourceChannelState.NoGuide, "override"));
        Assert.True(Keeps(AdminTvSourceChannelState.NoGuide, "off"));
        Assert.True(Keeps(AdminTvSourceChannelState.WithGuide, "name"));
        Assert.False(Keeps(AdminTvSourceChannelState.WithGuide, "none"));
        Assert.False(Keeps(AdminTvSourceChannelState.ByName, "override"));
        Assert.False(Keeps(AdminTvSourceChannelState.SharedGuide, "off"));
        // What a guide does not decide is left for the next read.
        Assert.True(Keeps(AdminTvSourceChannelState.Off, "override"));
    }
}
