using SiloPlayer.Core.Models.Tv;

namespace SiloPlayer.Core.Services.Tv;

/// <summary>A time the Full Guide offers to jump to.</summary>
/// <param name="StartMs">Where the view starts after the jump: the half hour that holds its instant.</param>
/// <param name="AtMs">The instant it is for, which names it. In a zone three quarters of an hour from UTC the view starts a
/// quarter hour before the hour.</param>
public readonly record struct GuideJump(bool IsTomorrow, long StartMs, long AtMs);

/// <summary>The times the Full Guide offers to jump to (WebUI <c>guideJumps</c>).</summary>
public static class GuideJumps
{
    private const long LaterMs = 2 * 60 * 60 * 1000;

    /// <summary>The next hour, two hours after it, and the start of tomorrow, in the zone the guide shows.</summary>
    public static IReadOnlyList<GuideJump> From(DateTimeOffset now, TimeZoneInfo zone)
        // Two days ahead: the day the clocks go back is 25 hours long.
        => Of(TvTimeZones.NextHour(now, zone).ToUnixTimeMilliseconds(),
            TvTimeZones.MidnightsWithin(now, now.AddDays(2), zone) is [var tomorrow, ..] ? tomorrow.ToUnixTimeMilliseconds() : null, now.ToUnixTimeMilliseconds());

    /// <summary>Earliest first. A late hour that is already tomorrow is offered once, as Tomorrow.</summary>
    internal static IReadOnlyList<GuideJump> Of(long nextHourMs, long? tomorrowMs, long nowMs)
    {
        GuideJump To(long at, bool tomorrow = false) => new(tomorrow, GuideFrame.Clamp(GuideFrame.StepStart(at), nowMs), at);
        var jumps = new List<GuideJump> { To(nextHourMs), To(nextHourMs + LaterMs) };
        if (tomorrowMs is not { } midnight) return jumps;
        var next = To(midnight, tomorrow: true);
        jumps.RemoveAll(jump => jump.StartMs == next.StartMs);
        jumps.Add(next);
        return jumps.OrderBy(jump => jump.StartMs).ToList();
    }
}

/// <summary>A program a search found that the rows listed do not name by themselves.</summary>
public sealed record GuideMatch(TvChannel Channel, string Title, DateTimeOffset StartAt, DateTimeOffset EndAt)
{
    /// <summary>How many are listed above the grid; the rest are found by their rows.</summary>
    public const int Shown = 12;

    /// <summary>
    /// What a search found further on in the schedule, or inside a run of short programs. A row names it when that very program
    /// is on now and has a cell: not in a block, nor while the guide shows another day.
    /// </summary>
    public static IReadOnlyList<GuideMatch> Of(IEnumerable<GuideRow> rows, DateTimeOffset now)
    {
        var found = new List<GuideMatch>();
        foreach (var row in rows)
        {
            if (row.Channel.Matched is not { ProgramTitle: { Length: > 0 } title, ProgramStartAt: { } start, ProgramEndAt: { } end } || end <= now) continue;
            if (start <= now && row.CellAt(start.ToUnixTimeMilliseconds())?.Cell.Program?.StartAt == start) continue;
            found.Add(new(row.Channel, title, start, end));
        }
        return found;
    }
}
