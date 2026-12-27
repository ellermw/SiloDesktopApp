using SiloPlayer.Core.Services.Tv;

namespace SiloPlayer.Tests.LiveGuide;

/// <summary>The time the lanes are laid out over and the stretches a view reads (WebUI <c>guideTimeline.test.ts</c>).</summary>
public sealed class GuideTimelineTests
{
    private const long Minute = 60_000, Hour = 60 * Minute;
    private static readonly DateTimeOffset Now = new(2026, 1, 2, 18, 10, 0, TimeSpan.Zero);
    private static readonly long NowMs = Now.ToUnixTimeMilliseconds();
    private static readonly GuideFrame Frame = GuideFrame.At(Now);
    private static readonly long Edge = Frame.AnchorMs + GuideFrame.StretchMs;

    [Fact]
    public void OpensOnOneStretchWhileTheLanesShowUpToFourHours()
    {
        Assert.Equal(new DateTimeOffset(2026, 1, 2, 17, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds(), Frame.AnchorMs);
        var left = NowMs - 30 * Minute;
        Assert.Equal(new GuideRange(0, 0), Frame.Needed(new(left, left + 4 * Hour)));
        // A wide screen has two, and what is read covers it and an hour past it.
        var wide = new GuideSpan(left, left + 400 * Minute);
        Assert.Equal(new GuideRange(0, 1), Frame.Needed(wide));
        Assert.True(Frame.SpanOf(1).ToMs >= wide.ToMs + Hour);
    }

    [Theory]
    [InlineData(-180, -61, 0, 0)]
    [InlineData(-180, -59, 0, 1)]
    [InlineData(-329, -240, 0, 0)]
    [InlineData(-331, -240, -1, 0)]
    public void ReadsTheNextStretchAnHourBeforeItComesOnScreenAndTheOneBeforeAtHalfAnHour(int from, int to, int first, int last)
        => Assert.Equal(new GuideRange(first, last), Frame.Needed(new(Edge + from * Minute, Edge + to * Minute)));

    [Fact]
    public void CutsTheStretchesAtTheEndsToWhatTheServerKeeps()
    {
        var last = Frame.Needed(new(Frame.MaxMs - Hour, Frame.MaxMs)).To;
        Assert.Equal(Frame.MaxMs, Frame.SpanOf(last).ToMs);
        // Nothing is asked for past the end, however far the view says it reaches.
        Assert.Equal(last, Frame.Needed(new(Frame.MaxMs, Frame.MaxMs + 9 * Hour)).To);
        Assert.True(Frame.SpanOf(last + 1) is var past && past.ToMs <= past.FromMs);
        Assert.Equal(Frame.MinMs, Frame.SpanOf(Frame.Needed(new(Frame.MinMs, Frame.MinMs + Hour)).From).FromMs);
        // 48 hours back and 14 days ahead, on half hours.
        Assert.InRange(NowMs - Frame.MinMs, 48 * Hour, 48 * Hour + 30 * Minute);
        Assert.InRange(Frame.MaxMs - NowMs, 335 * Hour, 336 * Hour);
        Assert.Equal((0, 0), (Frame.MinMs % GuideFrame.StepMs, Frame.MaxMs % GuideFrame.StepMs));
    }
}

/// <summary>The times to jump to (WebUI <c>guideJumps</c>), what a search found elsewhere, and how the lanes are measured.</summary>
public sealed class GuideJumpsTests
{
    private const long Minute = 60_000, Hour = 60 * Minute;
    private static readonly DateTimeOffset Start = new(2026, 1, 2, 18, 0, 0, TimeSpan.Zero);
    private static readonly long StartMs = Start.ToUnixTimeMilliseconds();

    private static string Jumps(long hour, long? tomorrow)
        => string.Join(' ', GuideJumps.Of(StartMs + hour * Minute, tomorrow is { } at ? StartMs + at * Minute : null, StartMs + 10 * Minute)
            .Select(jump => $"{(jump.IsTomorrow ? "tomorrow" : "time")}:{(jump.StartMs - StartMs) / Minute}/{(jump.AtMs - StartMs) / Minute}"));

    [Fact]
    public void OffersTheNextHourTwoHoursAfterItAndTomorrowEachOnce()
    {
        Assert.Equal("time:60/60 time:180/180 tomorrow:360/360", Jumps(60, 360));
        // In a zone 5:45 from UTC the view starts a quarter hour before the hour, and the chip still says the hour.
        Assert.Equal("time:30/45 time:150/165", Jumps(45, null));
        // A later hour that is already tomorrow is Tomorrow.
        Assert.Equal("time:60/60 tomorrow:180/180", Jumps(60, 180));
        // The next hour is midnight: Tomorrow comes first, then two hours into it.
        Assert.Equal("tomorrow:60/60 time:180/180", Jumps(60, 60));
    }

    [Theory]
    [InlineData("UTC", "2026-01-02T18:10:00Z", "2026-01-02T19:00:00Z")]
    [InlineData("UTC", "2026-01-02T18:00:00Z", "2026-01-02T19:00:00Z")]
    [InlineData("Asia/Kathmandu", "2026-01-02T18:10:00Z", "2026-01-02T18:15:00Z")]
    // The clocks go from 2:00 to 2:30 there: 2:00 is skipped.
    [InlineData("Australia/Lord_Howe", "2026-10-03T15:10:00Z", "2026-10-03T16:00:00Z")]
    public void TheNextHourIsTheZones(string zone, string now, string next)
        => Assert.Equal(DateTimeOffset.Parse(next, System.Globalization.CultureInfo.InvariantCulture),
            TvTimeZones.NextHour(DateTimeOffset.Parse(now, System.Globalization.CultureInfo.InvariantCulture), TvTimeZones.Find(zone)!));

    [Fact]
    public void TomorrowIsTheZonesMidnight()
    {
        var jumps = GuideJumps.From(Start, TvTimeZones.Find("Europe/Berlin")!);
        Assert.Equal((true, StartMs + 5 * Hour), (jumps[^1].IsTomorrow, jumps[^1].AtMs));
        Assert.Equal([StartMs + Hour, StartMs + 3 * Hour, StartMs + 5 * Hour], jumps.Select(jump => jump.StartMs));
    }

    [Fact]
    public void AMatchIsOfferedUnlessItsRowNamesItNow()
    {
        static GuideRow Row(string id, double from, bool inBlock = false) => new(new()
        {
            Id = id,
            Matched = new() { By = "program", ProgramTitle = "News", ProgramStartAt = Start.AddMinutes(from), ProgramEndAt = Start.AddMinutes(from + 30) },
        }, [GuideCell.Of(id, inBlock
            ? new() { Status = "block", StartAt = Start, EndAt = Start.AddHours(3), Block = new() { StartAt = Start, EndAt = Start.AddHours(3), ProgramCount = 9 } }
            : new() { Status = "program", StartAt = Start.AddMinutes(from), EndAt = Start.AddMinutes(from + 30), Program = new() { Id = "p", StartAt = Start.AddMinutes(from), EndAt = Start.AddMinutes(from + 30) } })]);

        var rows = new[] { Row("on now", 0), Row("in a block", 0, true), Row("later", 60), Row("over", -60), new GuideRow(new() { Id = "by name", Matched = new() { By = "channel" } }, []) };
        Assert.Equal(["in a block", "later"], GuideMatch.Of(rows, Start.AddMinutes(5)).Select(match => match.Channel.Id));
    }

    [Fact]
    public void TheColumnKeepsTheLanesTheirRoomAndTheChoiceItsValue()
    {
        Assert.Equal(304, GuideColumn.In(1400, null));
        Assert.Equal(480, GuideColumn.In(1400, 900));
        Assert.Equal(168, GuideColumn.In(1400, 20));
        Assert.Equal(360, GuideColumn.In(600, 480));
        Assert.Equal(168, GuideColumn.In(300, 480));
        Assert.Equal(480, GuideColumn.MaxIn(0));
        Assert.Equal(304, GuideColumn.Clamp(double.NaN));
        var scale = GuideScale.Of(wide: true, compact: false);
        Assert.Equal((300d, Hour), (Math.Round(scale.Pixels(Hour), 6), scale.Milliseconds(300)));
        Assert.Equal((136d, 104d), (GuideScale.Of(false, true).ColumnWidth, GuideScale.Of(false, false).ColumnWidth));
    }
}
