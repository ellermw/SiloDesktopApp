using System.Globalization;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Models.Tv;
using SiloPlayer.Core.Services.Tv;

namespace SiloPlayer.Tests.LiveGuide;

/// <summary>What a guide cell says at each width (WebUI <c>GuideCellBody.test.tsx</c>), and the panel for a cell.</summary>
public sealed class GuideCellTextTests : IDisposable
{
    private const string Range = "19:00 \u2013 21:00";
    private static readonly LiveTimeText Time = new("UTC", "24h", CultureInfo.GetCultureInfo("en-US"));
    private readonly IDisposable _english = AppStrings.UseForCurrentFlow(TvJson.English);

    public void Dispose() => _english.Dispose();

    private static GuideCell Of(TvGuideCell cell, TvProgramSummary? summary = null) => GuideCell.Of("c", cell) with { Summary = summary };

    /// <summary>"Voyage" from 19:00 to 21:00.</summary>
    private static GuideCell Film(Func<TvProgram, TvProgram>? change = null, bool picture = false)
    {
        var cell = GuideMade.Program("p", 60, 180);
        var program = cell.Program! with { Title = "Voyage", MediaItemId = "m", Rating = "TV-PG" };
        return Of(cell with { Program = change?.Invoke(program) ?? program }, new() { Year = 2019, BackdropUrl = picture ? "/b.webp" : null });
    }

    private static GuideCell Episode() => Film(program => program with { SeasonNumber = 1, EpisodeNumber = 9, Subtitle = "Racing Clouds" });

    private static string Text(GuideCell cell, double width, bool compact = false, bool selected = false)
    {
        var body = new GuideCellText(cell, Time).At(width, compact, selected);
        return $"{body.Lines}:{body.Title}|{body.Second}|{body.Tail}{(body.Picture ? " picture" : "")}{(body.Stack ? " stack" : "")}";
    }

    [Theory]
    [InlineData(43.9, "None:||")]
    [InlineData(44, "Small:Voyage||")]
    [InlineData(107, "Small:Voyage||")]
    [InlineData(108, "Two:Voyage|19:00|")]
    [InlineData(150, "Two:Voyage|19:00 \u2013 21:00|")]
    [InlineData(170, "Two:Voyage|19:00 \u2013 21:00| \u00b7 TV-PG")]
    [InlineData(180, "Two:Voyage (2019)|19:00 \u2013 21:00| \u00b7 TV-PG")]
    public void AFilmGainsItsTimesRatingAndYearWithItsWidth(double width, string expected) => Assert.Equal(expected, Text(Film(), width));

    [Theory]
    [InlineData(108, "Two:Voyage|S1:E9 \u00b7 Racing Clouds|")]
    [InlineData(259, "Two:Voyage (2019)|S1:E9 \u00b7 Racing Clouds|")]
    [InlineData(260, "Two:Voyage (2019)|S1:E9 \u00b7 Racing Clouds| \u00b7 19:00 \u2013 21:00")]
    public void AnEpisodeHasItsNumberAndNameThenItsTimes(double width, string expected) => Assert.Equal(expected, Text(Episode(), width));

    [Fact]
    public void OnlyTheSelectedCellShowsAPictureAndItsTextGivesWay()
    {
        Assert.Equal("Two:Voyage|19:00| picture", Text(Film(picture: true), 196, selected: true));
        Assert.DoesNotContain("picture", Text(Film(picture: true), 195, selected: true));
        Assert.DoesNotContain("picture", Text(Film(picture: true), 400));
        Assert.DoesNotContain("picture", Text(Film(picture: true), 400, compact: true, selected: true));
        Assert.DoesNotContain("picture", Text(Film(), 400, selected: true));
        Assert.Equal($"Two:Voyage (2019)|{Range}| \u00b7 TV-PG picture", Text(Film(picture: true), 268, selected: true));
    }

    [Fact]
    public void ACompactRowSaysNoTimesAndOffersThemInTheLabel()
    {
        Assert.Equal("One:Voyage (2019)||", Text(Film(), 400, compact: true));
        Assert.Equal("One:Voyage (2019)|S1:E9|Racing Clouds", Text(Episode(), 400, compact: true));
        Assert.Equal("Small:Voyage||", Text(Film(), 100, compact: true));
        // Too narrow for a word it has no text, which is not the same as having none to ask for.
        Assert.Equal(new GuideCellBody(GuideCellLines.None), new GuideCellText(Film(), Time).At(20, compact: true));
        foreach (var cell in new[] { Film(), Episode(), Of(GuideMade.Block(60, 180, 18)) })
        {
            Assert.Contains("19:00 to 21:00", new GuideCellText(cell, Time).Label(onNow: false));
            Assert.True(new GuideCellText(cell, Time).IsCutAt(900, compact: true));
            Assert.False(new GuideCellText(cell, Time).IsCutAt(900, compact: false));
            Assert.True(new GuideCellText(cell, Time).IsCutAt(200, compact: false));
        }
    }

    [Fact]
    public void ABlockAndEmptyTimeSayWhatStandsInForATitle()
    {
        var block = Of(GuideMade.Block(60, 180, 18, cutTo: 90));
        // The run's own times, not the cut cell's.
        Assert.Equal($"Two:18 short programs|{Range} \u00b7 2h 0m|", Text(block, 169));
        Assert.Equal($"Two:18 short programs|{Range} \u00b7 2h 0m| stack", Text(block, 170));
        Assert.Equal("One:18 short programs|| stack", Text(block, 400, compact: true));
        Assert.Equal("One:Nothing scheduled||", Text(Of(GuideMade.Gap(60, 180)), 60));
        var unlisted = Of(GuideMade.Program("n", 60, 180, listing: "none"));
        Assert.Equal("One:No listings||", Text(unlisted, 400));
        Assert.False(new GuideCellText(unlisted, Time).IsCutAt(100, compact: true));
        Assert.True(new GuideCellText(unlisted, Time).IsCutAt(40, compact: true));
        Assert.Equal("Nothing scheduled, 19:00 to 21:00", new GuideCellText(Of(GuideMade.Gap(60, 180)), Time).Label(true));
        Assert.Equal("No listings, 19:00 to 21:00", new GuideCellText(unlisted, Time).Label(true));
    }

    [Fact]
    public void TheLabelHasTheEpisodeAndThatItIsOnNow()
    {
        Assert.Equal("Voyage (2019) \u00b7 S1:E9 \u00b7 Racing Clouds, on now, 19:00 to 21:00", new GuideCellText(Episode(), Time).Label(true));
        Assert.Equal("Voyage (2019), 19:00 to 21:00", new GuideCellText(Film(), Time).Label(false));
        // A clip is timed to the second.
        Assert.Equal("Title clip, 19:00:00 to 19:00:30", new GuideCellText(Of(GuideMade.Program("clip", 60, 60.5)), Time).Label(false));
    }

    [Fact]
    public void AskingAgainMakesNothingNewAndANameNeedsEightCharacters()
    {
        var text = new GuideCellText(Episode(), Time);
        Assert.Equal(text.At(300, false), text.At(340, false));
        Assert.Same(text.At(300, false).Tail, text.At(340, false).Tail);
        Assert.Equal((8, 5), (GuideCellText.NameFloor("Racing Clouds"), GuideCellText.NameFloor("Pilot")));
    }

    [Theory]
    [InlineData("8:40 PM \u2013 9:40 PM", " \u00B7 8:40 PM \u2013 9:40 PM")]
    // Read from the right: the dot written last stands at the left, beside the name.
    [InlineData("\u0668:\u0664\u0660 \u0645 \u2013 \u0669:\u0664\u0660 \u0645", "\u0668:\u0664\u0660 \u0645 \u2013 \u0669:\u0664\u0660 \u0645 \u00B7\u00A0")]
    // Digits alone are read from the left in every language.
    [InlineData("\u0662\u0660:\u0664\u0660 \u2013 \u0662\u0661:\u0664\u0660", " \u00B7 \u0662\u0660:\u0664\u0660 \u2013 \u0662\u0661:\u0664\u0660")]
    public void TheDotBeforeTheTimesStandsBesideTheEpisode(string times, string expected) => Assert.Equal(expected, GuideCellText.After(times));

    [Fact]
    public void ThePanelOfACellHasItsOwnTimesAndWhatFollowsOnTheRow()
    {
        var row = GuideMade.Row("c", 0, 360, GuideMade.Program("a", -30, 60), GuideMade.Block(60, 90, 7), GuideMade.Program("b", 120, 150), GuideMade.Program("d", 150, 200), GuideMade.Program("e", 200, 360));
        var guide = new GuideRow(row.Channel, row.Cells.Select(cell => GuideCell.Of("c", cell)).ToArray());
        var panel = LiveProgramPanel.Of(guide, guide.Cells[0], GuideMade.At(5));
        Assert.Equal((GuideMade.At(-30), GuideMade.At(60), true), (panel.StartAt, panel.EndAt, panel.OnNow));
        // Empty time is passed over; a block is named by its count.
        Assert.Equal(["7 short programs", "Title b", "Title d"], panel.UpNext.Select(next => next.Heading));
        Assert.Equal(GuideMade.At(120), panel.UpNext[1].StartAt);
        Assert.Equal((7, false, 3), LiveProgramPanel.Of(guide, guide.Cells[1], GuideMade.At(5)) is var block ? (block.BlockCount, block.OnNow, block.UpNext.Count) : default);
        Assert.Empty(LiveProgramPanel.Of(guide, guide.Cells[^1], GuideMade.At(5)).UpNext);
        var night = Of(GuideMade.Program("n", 0, 60, listing: "none"));
        Assert.True(LiveProgramPanel.Of(new(row.Channel, [night, .. guide.Cells.Skip(1)]), night, GuideMade.At(5)) is { Unlisted: true, Program: null, UpNext: [] });
    }

    [Fact]
    public void WhatPlaysInsideABlockIsItsOwnWhileItIsOnAir()
    {
        var block = Of(GuideMade.Block(0, 60));
        static TvOnNowProgram Playing(double from) => new() { Program = new() { Id = "clip", StartAt = GuideMade.At(from), EndAt = GuideMade.At(from + 3) } };
        Assert.NotNull(LiveProgramPanel.PlayingIn(block, Playing(10), GuideMade.At(11)));
        // In the moments after the block its own read already names what comes after.
        Assert.Null(LiveProgramPanel.PlayingIn(block, Playing(60), GuideMade.At(59.9)));
        Assert.Null(LiveProgramPanel.PlayingIn(block, Playing(10), GuideMade.At(60)));
        Assert.Null(LiveProgramPanel.PlayingIn(Film(), Playing(70), GuideMade.At(70)));
        Assert.Null(LiveProgramPanel.PlayingIn(block, null, GuideMade.At(11)));
    }
}
