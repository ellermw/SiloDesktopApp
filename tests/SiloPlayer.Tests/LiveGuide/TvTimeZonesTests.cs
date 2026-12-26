using System.Globalization;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Services.Tv;

namespace SiloPlayer.Tests.LiveGuide;

public sealed class TvTimeZonesTests
{
    private static readonly DateTimeOffset Winter = TvTestClock.Start;
    private static readonly CultureInfo Us = CultureInfo.GetCultureInfo("en-US");

    private static TimeZoneInfo Zone(string id) => TvTimeZones.Find(id)!;
    // Windows writes a narrow no-break space before AM and PM in some releases.
    private static string Plain(string text) => text.Replace('\u202f', ' ').Replace('\u00a0', ' ');

    [Fact]
    public void AZoneIsNamedAsPeopleCallItAndNotByItsId()
    {
        Assert.Equal("Central European Time", TvTimeZones.Name("Europe/Berlin", Winter, Us));
        Assert.Equal("Pacific Time", TvTimeZones.Name("America/Los_Angeles", Winter, Us));
        // The name in force where the language has no generic one, and the id where nobody knows the zone.
        Assert.Equal("Coordinated Universal Time", TvTimeZones.Name("UTC", Winter, Us));
        Assert.Equal("Mars/Olympus_Mons", TvTimeZones.Name("Mars/Olympus_Mons", Winter, Us));
        // Zones that share a name are told apart by their city.
        Assert.Equal("Berlin \u00b7 Central European Time", TvTimeZones.ChoiceLabel("Europe/Berlin", Winter, Us));
        Assert.Equal("Paris \u00b7 Central European Time", TvTimeZones.ChoiceLabel("Europe/Paris", Winter, Us));
        Assert.Equal("Mitteleurop\u00e4ische Zeit", TvTimeZones.Name("Europe/Berlin", Winter, CultureInfo.GetCultureInfo("de-DE")));
    }

    [Fact]
    public void AZonesFewLettersFollowTheSeasonAndFallBackToTheOffset()
    {
        Assert.Equal("PST", TvTimeZones.Abbreviation("America/Los_Angeles", Winter, Us));
        Assert.Equal("PDT", TvTimeZones.Abbreviation("America/Los_Angeles", Winter.AddMonths(6), Us));
        Assert.Equal("CET", TvTimeZones.Abbreviation("Europe/Berlin", Winter, Us));
        Assert.Equal("UTC", TvTimeZones.Abbreviation("UTC", Winter, Us));
        Assert.Equal("GMT+5:45", TvTimeZones.Abbreviation("Asia/Kathmandu", Winter, Us));
        Assert.Equal("Mars/Olympus_Mons", TvTimeZones.Abbreviation("Mars/Olympus_Mons", Winter, Us));
    }

    [Fact]
    public void ThePickerOffersZonesThisPcCanUseAndItsOwnIsOne()
    {
        var choices = TvTimeZones.Choices(Winter, Us);
        Assert.InRange(choices.Count, 100, 700);
        Assert.Contains(choices, choice => choice.Id == "UTC");
        Assert.Contains(choices, choice => choice is { Id: "Europe/Berlin", Label: "Berlin \u00b7 Central European Time" });
        Assert.All(choices, choice => Assert.NotNull(TvTimeZones.Find(choice.Id)));
        Assert.Equal(TimeZoneInfo.Local.GetUtcOffset(Winter), Zone(TvTimeZones.DeviceZone).GetUtcOffset(Winter));
    }

    [Fact]
    public void ANewDayStartsWhereItDoesInTheZoneShown()
    {
        // 18:00 to 24:00 UTC: midnight is the window's end, not inside it.
        Assert.Empty(TvTimeZones.MidnightsWithin(Winter, Winter.AddHours(6), Zone("UTC")));
        Assert.Equal([Winter.AddHours(5)], TvTimeZones.MidnightsWithin(Winter, Winter.AddHours(6), Zone("Europe/Berlin")));
        // 23:45 to 05:45 in Kathmandu, whose offset is not a whole half hour.
        var midnight = Assert.Single(TvTimeZones.MidnightsWithin(Winter, Winter.AddHours(6), Zone("Asia/Kathmandu")));
        Assert.Equal(Winter.AddMinutes(15), midnight);
        Assert.Equal(new DateOnly(2026, 1, 3), TvTimeZones.Day(midnight, Zone("Asia/Kathmandu")));
        Assert.Equal(new DateOnly(2026, 1, 2), TvTimeZones.Day(midnight.AddTicks(-1), Zone("Asia/Kathmandu")));
        // A window that opens exactly at midnight marks none.
        var day = new DateTimeOffset(2026, 1, 3, 0, 0, 0, TimeSpan.Zero);
        Assert.Empty(TvTimeZones.MidnightsWithin(day, day.AddHours(6), Zone("UTC")));
        // The day the clocks go forward is 23 hours long.
        var newYork = Zone("America/New_York");
        var spring = new DateTimeOffset(2026, 3, 8, 5, 0, 0, TimeSpan.Zero);
        Assert.Equal([spring.AddHours(23)], TvTimeZones.MidnightsWithin(spring, spring.AddHours(24), newYork));
    }

    [Fact]
    public void ADayAndATimeAreWrittenInTheZoneAndTheViewersOwnWay()
    {
        var at = new DateTimeOffset(2026, 12, 3, 19, 14, 0, TimeSpan.Zero);
        var us = new LiveTimeText("Europe/Berlin", "auto", Us);
        Assert.Equal("Thursday, December 3", us.Day(at));
        Assert.Equal("Thu, Dec 3", us.Day(at, brief: true));
        Assert.Equal("8:14 PM", Plain(us.Time(at)));
        Assert.Equal("Friday, December 4", us.Day(at.AddHours(4)));
        Assert.Equal("20:14", new LiveTimeText("Europe/Berlin", "24h", Us).Time(at));
        var german = new LiveTimeText("Europe/Berlin", "auto", CultureInfo.GetCultureInfo("de-DE"));
        Assert.Equal(("Donnerstag, 3. Dezember", "20:14"), (german.Day(at), german.Time(at)));
        // A zone this PC does not have is its own.
        Assert.Equal(TvTimeZones.DeviceZone, new LiveTimeText("Mars/Olympus_Mons", "auto", Us).ZoneId);
    }

    [Theory]
    [InlineData("18:00:00", "19:30:00", "6:00 PM", "7:30 PM")]
    // Inside one minute it would read as the same time twice, and a clip of twenty seconds as a minute.
    [InlineData("18:00:05", "18:00:45", "6:00:05 PM", "6:00:45 PM")]
    [InlineData("10:06:43", "10:07:03", "10:06:43 AM", "10:07:03 AM")]
    [InlineData("10:06:00", "10:07:00", "10:06 AM", "10:07 AM")]
    [InlineData("10:06:43", "10:36:43", "10:06 AM", "10:36 AM")]
    public void ASpanIsGivenToTheSecondOnlyWhereMinutesWouldMisread(string start, string end, string from, string to)
    {
        static DateTimeOffset At(string time) => new(new DateOnly(2026, 1, 2).ToDateTime(TimeOnly.Parse(time, CultureInfo.InvariantCulture)), TimeSpan.Zero);
        var text = new LiveTimeText("UTC", "auto", Us);
        var span = text.Span(At(start), At(end));
        Assert.Equal((from, to), (Plain(span.Start), Plain(span.End)));
        Assert.Equal(from, Plain(text.Start(At(start), At(end))));
    }

    [Theory]
    [InlineData("2026-03-07T18:00:00-05:00", "2026-03-07T21:15:00-05:00", "9:15 PM")]
    [InlineData("2026-03-07T18:00:00-05:00", "2026-03-08T01:15:00-05:00", "Tomorrow 1:15 AM")]
    // A day of 23 hours lies between.
    [InlineData("2026-03-07T23:30:00-05:00", "2026-03-09T00:15:00-04:00", "Mon, Mar 9 12:15 AM")]
    [InlineData("2026-03-08T00:30:00-05:00", "2026-03-07T23:59:00-05:00", "Sat, Mar 7 11:59 PM")]
    public void ALaterProgramSaysItsDayWhenItIsNotToday(string now, string start, string expected)
    {
        using var english = AppStrings.UseForCurrentFlow(TvJson.English);
        var text = new LiveTimeText("America/New_York", "auto", Us);
        Assert.Equal(expected, Plain(text.Upcoming(DateTimeOffset.Parse(start, CultureInfo.InvariantCulture), DateTimeOffset.Parse(now, CultureInfo.InvariantCulture))));
    }
}
