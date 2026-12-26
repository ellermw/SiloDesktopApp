using System.Globalization;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Models.Tv;
using SiloPlayer.Core.Services.Tv;

namespace SiloPlayer.Tests.LiveGuide;

/// <summary>What the details say of a program (WebUI <c>panelData.test.ts</c>, <c>ProgramFacts.tsx</c>), and the channels' colors.</summary>
public sealed class LiveProgramPanelTests
{
    private static readonly DateTimeOffset Start = new(2026, 1, 2, 18, 0, 0, TimeSpan.Zero);

    private static TvProgram Program(string id = "p", double from = 0, double minutes = 60) => new() { Id = id, Title = "Title " + id, StartAt = Start.AddMinutes(from), EndAt = Start.AddMinutes(from + minutes) };

    private static LiveProgramPanel Panel(TvProgram program, TvProgramSummary? summary = null, params TvProgram[] following) => LiveProgramPanel.Of(new()
    {
        Channel = new() { Id = "c", Name = "News" },
        Now = new() { Program = program, Summary = summary },
        Upcoming = new(following.Select(next => new TvOnNowProgram { Program = next })),
    })!;

    [Fact]
    public void AProgramThatEndedIsNotShownAsOnNowAndThreeFollow()
    {
        var panel = Panel(Program(), null, Program("a", 60), Program("b", 120), Program("c", 180), Program("d", 240));
        Assert.True(panel.IsOnNow(Start.AddMinutes(59)));
        Assert.False(panel.IsOnNow(Start.AddMinutes(60)));
        Assert.Equal(["a", "b", "c"], panel.UpNext.Select(next => next.Key));
        Assert.Null(LiveProgramPanel.Of(new() { Channel = new() { Id = "c" } }));
    }

    [Fact]
    public void ClipsThatStartInsideOneMinuteAreTimedToTheSecond()
    {
        using var _ = AppStrings.UseForCurrentFlow(TvJson.English);
        var time = new LiveTimeText("UTC", "24h", CultureInfo.GetCultureInfo("en-US"));
        Assert.Equal(["19:00", "20:00"], Panel(Program(), null, Program("a", 60), Program("b", 120)).UpNextTimes(time));
        Assert.Equal(["19:00:00", "19:00:30"], Panel(Program(), null, Program("a", 60, .5), Program("b", 60.5, .5)).UpNextTimes(time));
    }

    [Fact]
    public void TheFactsSayTheKindOnceAndPreferTheLibrarysWords()
    {
        using var _ = AppStrings.UseForCurrentFlow(TvJson.English);
        var program = Program() with { Kind = "news", Rating = "TV-G", Categories = ["News", " Local ", "Local", "Talk", "More"], IsLive = true, IsNew = true, IsPremiere = true, StarRating = "3/4" };
        Assert.Equal("Kind:News Rating:TV-G Length:1h 0m Live:Live Genre:Local Genre:Talk First:Premiere Stars:3/4",
            string.Join(' ', Panel(program).Facts(Start).Select(fact => $"{fact.Kind}:{fact.Text}")));
        var known = new TvProgramSummary { Genres = ["Drama"], ContentRating = "PG-13", Runtime = 95 };
        Assert.Equal("Rating:PG-13 Length:1h 35m Genre:Drama First:New",
            string.Join(' ', Panel(program with { Kind = "opera", IsPremiere = false, StarRating = null }, known).Facts(Start.AddHours(2)).Select(fact => $"{fact.Kind}:{fact.Text}")));
        Assert.Equal([LiveMark.Live, LiveMark.Premiere, LiveMark.New, LiveMark.None],
            [LiveMarks.Of(program, true), LiveMarks.Of(program, false), LiveMarks.Of(program with { IsPremiere = false }, false), LiveMarks.Of(null, true)]);
    }

    [Fact]
    public void ABlockIsNamedByItsCountAndOtherTimeByWhyNothingIsKnown()
    {
        using var _ = AppStrings.UseForCurrentFlow(TvJson.English);
        var channel = new TvChannel { Id = "c", Name = "Clips" };
        Assert.Equal("7 short programs", new LiveProgramPanel { Channel = channel, BlockCount = 7 }.Heading);
        Assert.Equal("1 short program", LiveProgramPanel.BlockHeading(1));
        Assert.Equal("No listings", new LiveProgramPanel { Channel = channel, Unlisted = true }.Heading);
        Assert.Equal("Nothing scheduled", new LiveProgramPanel { Channel = channel }.Heading);
        Assert.False(new LiveProgramPanel { Channel = channel }.Scheduled);
        Assert.Equal("1 channel", LiveStrings.Channels(1));
        Assert.Equal("Documentary", LiveStrings.Kind("documentary"));
    }

    [Fact]
    public void AFailureSaysTheServersSentenceAndNeverTheOneAboutItsCursor()
    {
        using var _ = AppStrings.UseForCurrentFlow(TvJson.English);
        Assert.Equal("Off air for maintenance.", LiveStrings.Failure(new Core.Api.ApiException("upstream", "Off air for maintenance.", 502), "Local."));
        Assert.Equal("Local.", LiveStrings.Failure(new Core.Api.ApiException("invalid_cursor", "The cursor is stale.", 400) { ProblemType = "invalid_cursor" }, "Local."));
        Assert.Equal("Local.", LiveStrings.Failure(new HttpRequestException("socket"), "Local."));
    }

    [Fact]
    public void AColorThisBuildDoesNotKnowIsNoneAndAPlaceholderIsAlwaysTheSameAndNeverGrey()
    {
        Assert.Equal(0xDC2626u, ChannelColors.Of("red")!.Value.Tile);
        Assert.Null(ChannelColors.Of("chartreuse"));
        Assert.Null(ChannelColors.Of(null));
        Assert.Equal(ChannelColors.Of("purple"), ChannelColors.OfKind("movie"));
        Assert.Null(ChannelColors.OfKind("opera"));
        var slate = ChannelColors.Of("slate")!.Value;
        foreach (var name in new[] { "", "News", "Channel 5", "\ud83d\ude00", "Kino" })
        {
            Assert.Equal(ChannelColors.Placeholder(name), ChannelColors.Placeholder(name));
            Assert.NotEqual(slate, ChannelColors.Placeholder(name));
        }
        // By the WebUI's own hash: "News" is 2424563, the fourth of the ten it can be.
        Assert.Equal(ChannelColors.Of("green"), ChannelColors.Placeholder("News"));
    }
}
