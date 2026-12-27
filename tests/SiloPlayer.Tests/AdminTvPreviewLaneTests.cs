using System.Globalization;
using SiloPlayer.Core.Models.Admin;
using SiloPlayer.Core.Services.Admin;
using SiloPlayer.Core.Services.Tv;

namespace SiloPlayer.Tests;

/// <summary>The preview's guide row (WebUI <c>channelPreview.ts</c>, <c>guideCell.ts</c> and the preview's cases of <c>AdminTvChannelEditor.test.tsx</c>).</summary>
public sealed class AdminTvPreviewLaneTests
{
    private static readonly DateTimeOffset Start = new(2026, 1, 2, 19, 0, 0, TimeSpan.Zero);
    private static readonly CultureInfo Us = CultureInfo.GetCultureInfo("en-US");

    // Windows writes a narrow no-break space before AM and PM in some releases.
    private static string Plain(string text) => text.Replace('\u202f', ' ').Replace('\u00a0', ' ');

    private static AdminTvPreviewSlot Movie(double from, double minutes, string title = "Night Harbor", string id = "m1") => new()
    {
        Kind = "program", StartAt = Start.AddMinutes(from), EndAt = Start.AddMinutes(from + minutes), ProgramCount = 1, MediaItemId = id, MediaType = "movie", Title = title, Year = 1968, ContentRating = "R",
    };

    private static AdminTvPreviewSlot Episode(double from, double minutes) => new()
    {
        Kind = "program", StartAt = Start.AddMinutes(from), EndAt = Start.AddMinutes(from + minutes), ProgramCount = 1, MediaItemId = "e1", MediaType = "episode", Title = "Cold Meridian",
        Subtitle = "Pilot", SeasonNumber = 1, EpisodeNumber = 1, Year = 2001,
    };

    private static AdminTvPreviewSlot Block(double from, double minutes, int count = 14) => new() { Kind = "block", StartAt = Start.AddMinutes(from), EndAt = Start.AddMinutes(from + minutes), ProgramCount = count };

    private static AdminTvPreviewLane Lane(string zone, params AdminTvPreviewSlot[] slots) =>
        new(new() { From = Start, To = Start.AddHours(24), Slots = slots }, new LiveTimeText(zone, "12h", Us));

    [Fact]
    public void ACellStandsWhereItsProgramAirsAtTwoHundredPixelsAnHour()
    {
        // The first began before now: it is cut at the start, and its times stay its own.
        var lane = Lane("UTC", Movie(-30, 96), Episode(66, 44), Block(110, 30), Movie(140, 0.1), Movie(1430, 60, id: "m2"));
        Assert.Equal(4800, lane.Width, 3);
        Assert.Equal((0d, 220d), (lane.Cells[0].Left, Math.Round(lane.Cells[0].Width, 3)));
        Assert.Equal((220d, 146.667), (Math.Round(lane.Cells[1].Left, 3), Math.Round(lane.Cells[1].Width, 3)));
        Assert.True(lane.Cells[2].IsBlock);
        // A few seconds are still something to see, and what runs past the end is cut there.
        Assert.Equal(2, lane.Cells[3].Width);
        Assert.Equal(lane.Width, lane.Cells[4].Left + lane.Cells[4].Width, 3);
        Assert.Equal("6:30 PM \u2013 8:06 PM \u00b7 1h 36m \u00b7 R", Plain(lane.TextOf(0).Facts));
        Assert.Equal("Now 7:00 PM", Plain(lane.Now));
    }

    [Fact]
    public void WhatACellSaysDependsOnItsWidth()
    {
        AdminTvPreviewLines? At(AdminTvPreviewSlot slot) => Lane("UTC", slot).LinesOf(0);
        // An hour is 200 pixels wide.
        Assert.Null(At(Movie(0, 13)));
        Assert.Equal(new("Night Harbor", IsSmall: true), At(Movie(0, 20)));
        Assert.Equal(("Night Harbor", "7:00 PM"), (At(Movie(0, 40))!.Title, Plain(At(Movie(0, 40))!.Second!)));
        Assert.Equal(("Night Harbor", "7:00 PM \u2013 7:52 PM \u00b7 R"), (At(Movie(0, 52))!.Title, Plain(At(Movie(0, 52))!.Second!)));
        Assert.Equal("Night Harbor (1968)", At(Movie(0, 60))!.Title);
        Assert.Equal(new("Cold Meridian", "S1:E1 \u00b7 Pilot"), At(Episode(0, 60)));
        var wide = At(Episode(0, 90))!;
        Assert.Equal(("Cold Meridian", "S1:E1 \u00b7 Pilot", " \u00b7 7:00 PM \u2013 8:30 PM"), (wide.Title, wide.Second, Plain(wide.SecondEnd!)));
        var block = At(Block(0, 45))!;
        Assert.Equal(("14 short programs", "7:00 PM \u2013 7:45 PM \u00b7 45m", false), (block.Title, Plain(block.Second!), block.HasMark));
        Assert.True(At(Block(0, 60))!.HasMark);
        Assert.Equal("1 short program", At(Block(0, 60, 1))!.Title);
    }

    [Fact]
    public void TheLineUnderTheRowAndTheLabelSayAllOfIt()
    {
        var lane = Lane("UTC", Movie(0, 96), Episode(96, 44), Block(140, 30));
        Assert.Equal(("Night Harbor (1968)", "Night Harbor (1968), on now, 7:00 PM to 8:36 PM"), (lane.TextOf(0).Heading, Plain(lane.TextOf(0).Label)));
        Assert.Equal(("Cold Meridian \u00b7 S1:E1 \u00b7 Pilot", "8:36 PM \u2013 9:20 PM \u00b7 44m"), (lane.TextOf(1).Heading, Plain(lane.TextOf(1).Facts)));
        Assert.Equal("14 short programs, 9:20 PM to 9:50 PM", Plain(lane.TextOf(2).Label));
    }

    [Fact]
    public void ACellTakesTheChannelsTypeOrItsOwn()
    {
        var lane = Lane("UTC", Movie(0, 60), Episode(60, 60), Block(120, 60));
        Assert.Equal(["movie", "series", null], Enumerable.Range(0, 3).Select(at => lane.KindOf(at, "")));
        Assert.Equal(["news", "news", "news"], Enumerable.Range(0, 3).Select(at => lane.KindOf(at, "news")));
        Assert.All(Enumerable.Range(0, 3), at => Assert.Null(lane.KindOf(at, "none")));
    }

    [Fact]
    public void TheRulerHasTheViewersOwnHoursAlsoInAHalfHourZone()
    {
        // 19:00 UTC is 00:30 in Kolkata: its hours are at half past.
        var lane = Lane("Asia/Kolkata", Movie(0, 60));
        Assert.Equal(24, lane.Hours.Count);
        Assert.Equal((100d, "1:00 AM", false, false), (lane.Hours[0].Left, Plain(lane.Hours[0].Text), lane.Hours[0].IsDay, lane.Hours[0].IsCovered));
        // Midnight is said as the day it starts.
        var day = Assert.Single(lane.Hours, hour => hour.IsDay);
        Assert.Equal((4700d, "Sun, Jan 4"), (day.Left, day.Text));
        // An hour the mark of now stands over keeps its line and hides its text.
        var near = new AdminTvPreviewLane(new() { From = Start.AddMinutes(45), To = Start.AddHours(24) }, new LiveTimeText("UTC", "12h", Us));
        Assert.True(near.Hours[0].IsCovered);
        Assert.False(near.Hours[1].IsCovered);
    }

    [Fact]
    public void OnlyTheCellsInViewAreFound()
    {
        // Ten minutes each: 144 cells of 33 pixels.
        var lane = Lane("UTC", [.. Enumerable.Range(0, 144).Select(at => Movie(at * 10, 10, id: "m" + at))]);
        Assert.Equal((0, 30), lane.Within(-500, 1000));
        var (first, end) = lane.Within(1000, 2000);
        Assert.True(lane.Cells[first].Left <= 1000 && lane.Cells[first].Left + lane.Cells[first].Width > 1000);
        Assert.True(lane.Cells[end - 1].Left < 2000 && lane.Cells[end].Left >= 2000);
        Assert.Equal((144, 144), lane.Within(4801, 6000));
        Assert.Equal((0, 0), Lane("UTC").Within(0, 1000));
    }

    [Fact]
    public void AnEntryIsKnownAgainInTheNextAnswer()
    {
        // The same film twice in a day is two entries.
        var lane = Lane("UTC", Movie(0, 60), Movie(60, 60), Block(120, 60));
        Assert.Equal(3, lane.Cells.Select(cell => cell.Key).Distinct().Count());
        var next = Lane("UTC", Episode(0, 60), Movie(60, 60));
        Assert.Equal(1, next.IndexOf(lane.Cells[1].Key));
        Assert.Equal(-1, next.IndexOf(lane.Cells[0].Key));
        Assert.Equal(-1, next.IndexOf(null));
    }
}
