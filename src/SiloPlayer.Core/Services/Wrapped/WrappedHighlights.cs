using static SiloPlayer.Core.Services.Wrapped.WrappedFormat;

namespace SiloPlayer.Core.Services.Wrapped;

/// <summary>Which titles the drawn scenes borrow their artwork from (official <c>wrappedArt.ts</c>).</summary>
public static class WrappedArt
{
    /// <summary>Every title in the report once, most watched first.</summary>
    public static IReadOnlyList<WrappedTitle> ReportTitles(WrappedReport report)
        => [.. new[] { report.TopSeries ?? [], report.TopMovies ?? [], report.MonthlyWinners ?? [] }
            .SelectMany(titles => titles)
            .Concat(new[] { report.EpisodeRun, report.Rewatch, report.FirstTitle, report.LatestTitle }.OfType<WrappedTitle>())
            .OrderByDescending(title => title.WatchSeconds ?? 0)
            // The same title can also appear with its time for a month or a single day.
            .DistinctBy(title => (title.Kind, title.Title, title.Year))];

    /// <summary>The posters beside the watching style.</summary>
    public static IReadOnlyList<WrappedTitle> WallTitles(WrappedReport report)
        => [.. ReportTitles(report).Where(title => !string.IsNullOrWhiteSpace(title.PosterUrl)).Take(6)];
}

/// <summary>What the year says about how the profile watches (official <c>wrappedStyle.ts</c>).</summary>
public static class WrappedStyles
{
    public const string Explorer = "explorer";
    private const double Hour = 3600;

    /// <summary>
    /// The habit that stands out most, <see cref="Explorer"/> when none does, null on very little viewing. Each habit scores 1 when
    /// it is strong enough to count and at most 2, so one extreme habit does not win every year; on a tie the earlier, less common
    /// one wins.
    /// </summary>
    public static string? For(WrappedReport report)
    {
        if (report.WatchSeconds < 5 * Hour) return null;
        var topSeries = report.TopSeries?.FirstOrDefault()?.WatchSeconds ?? 0;
        var series = report.Series ?? 0;
        (string Style, double Score)[] habits =
        [
            ("rewatcher", (report.Rewatch?.Watches ?? 0) / 3d),
            ("premiere", (report.PremiereEpisodes ?? 0) / 15d),
            ("season", (report.SeasonTitle?.Episodes ?? 0) / 8d),
            ("oldSoul", report.Decade is > 0 and < 2000 && report.Movies + report.Episodes >= 10 ? 1.5 : 0),
            ("cinephile", report.Movies > report.Episodes ? report.Movies / 25d : 0),
            ("loyalist", topSeries >= 10 * Hour ? topSeries / report.WatchSeconds / .3 : 0),
            ("sampler", series >= 10 ? (report.SeriesSampled ?? 0) / (double)series / .4 : 0),
            ("binger", (report.EpisodeRun?.Episodes ?? 0) / 6d),
            ("ritual", (report.LongestStreak ?? 0) / 10d),
        ];
        var (style, best) = (Explorer, 0d);
        foreach (var (habit, score) in habits)
        {
            var capped = Math.Min(score, 2);
            if (capped >= 1 && capped > best) (style, best) = (habit, capped);
        }
        return style;
    }

    /// <summary>The title a style is about. The others describe the whole poster wall.</summary>
    public static WrappedTitle? TitleOf(string style, WrappedReport report) => style switch
    {
        "rewatcher" => report.Rewatch,
        "premiere" => report.PremiereTitle,
        "season" => report.SeasonTitle,
        "binger" => report.EpisodeRun,
        "loyalist" => report.TopSeries?.FirstOrDefault(),
        "oldSoul" => report.DecadeTitle,
        _ => null,
    };

    public static string Name(string style) => T($"web.wrapped.style.{style}.name", style switch
    {
        "rewatcher" => "Favorite on Repeat",
        "premiere" => "First to Press Play",
        "season" => "Full Season in One Run",
        "oldSoul" => "New Releases Can Wait",
        "cinephile" => "Movies First",
        "loyalist" => "One Show All Year",
        "sampler" => "Trying Every Show",
        "binger" => "Just One More Episode",
        "ritual" => "Right on Schedule",
        _ => "A Little of Everything",
    });

    public static string Tease(string style) => T($"web.wrapped.style.{style}.tease", style switch
    {
        "rewatcher" => "You have a whole library of movies you have never seen, and you still picked this one.",
        "premiere" => "Nobody gets the chance to spoil a new episode for you.",
        "season" => "When a whole season is ready, you see no reason to spread it out over months.",
        "oldSoul" => "You let everyone else test the new releases while you go straight to the classics.",
        "cinephile" => "When a show asks for several seasons, you politely pick a movie instead.",
        "loyalist" => "You probably hum the theme song without even noticing.",
        "sampler" => "You give plenty of shows a chance before deciding which ones earn a second visit.",
        "binger" => "Nobody believes you when you say you are only watching one episode.",
        "ritual" => "You press play every day more reliably than most trains arrive.",
        _ => "Nobody who looks at your history can guess what you play next.",
    });

    public static string Proof(string style, WrappedReport report)
    {
        var key = $"web.wrapped.style.{style}.proof";
        switch (style)
        {
            case "rewatcher":
            {
                var (title, count) = (report.Rewatch?.Title ?? "", report.Rewatch?.Watches ?? 0);
                return T(key, count == 1 ? $"You watched {title} from start to finish 1 time." : $"You watched {title} from start to finish {Count(count)} times.", ("title", title), ("count", count));
            }
            case "binger":
            {
                var (title, count) = (report.EpisodeRun?.Title ?? "", report.EpisodeRun?.Episodes ?? 0);
                return T(key, count == 1 ? $"You watched 1 episode of {title} in one day." : $"You watched {Count(count)} episodes of {title} in one day.", ("title", title), ("count", count));
            }
            case "premiere":
            {
                var count = report.PremiereEpisodes ?? 0;
                return T(key, count == 1 ? "You watched 1 episode on the day it aired." : $"You watched {Count(count)} episodes on the days they aired.", ("count", count));
            }
            case "season":
            {
                var (title, count, days) = (report.SeasonTitle?.Title ?? "", report.SeasonTitle?.Episodes ?? 0, DayCount(report.SeasonDays ?? 0));
                return T(key, $"You finished a whole season of {title} ({(count == 1 ? "1 episode" : Count(count) + " episodes")}) in {days}.", ("title", title), ("count", count), ("days", days));
            }
            case "sampler":
            {
                var (count, total) = (report.SeriesSampled ?? 0, Number(report.Series ?? 0));
                return T(key, count == 1 ? $"You watched one episode of 1 series out of {total} this year." : $"You watched one episode each of {Count(count)} series out of {total} this year.", ("count", count), ("total", total));
            }
            case "ritual":
            {
                var count = report.LongestStreak ?? 0;
                return T(key, count == 1 ? "Your longest streak was 1 day." : $"Your longest streak was {Count(count)} days in a row.", ("count", count));
            }
            case "loyalist":
            {
                var top = report.TopSeries?.FirstOrDefault();
                var (title, time) = (top?.Title ?? "", Duration(top?.WatchSeconds ?? 0));
                return T(key, $"You spent {time} watching {title} this year.", ("title", title), ("duration", time));
            }
            case "cinephile":
                return T(key, report.Movies == 1 ? "You watched 1 movie this year." : $"You watched {Count(report.Movies)} movies this year.", ("count", report.Movies));
            case "oldSoul":
            {
                var decade = WrappedScenes.Decade(report.Decade ?? 0);
                return T(key, $"You spent more time with titles from the {decade} than any other decade.", ("decade", decade));
            }
            default:
            {
                var count = report.Movies + report.Episodes;
                return T(key, count == 1 ? "You watched 1 movie or episode, and no pattern won." : $"You watched {Count(count)} different movies and episodes, and no pattern won.", ("count", count));
            }
        }
    }
}

/// <param name="Figure">Large text for a habit without a poster.</param>
public sealed record WrappedHabit(string Id, string Label, string Line, string? Figure = null, WrappedTitle? Item = null);

/// <summary>The cards of the habits scene (official <c>wrappedHabits.ts</c>).</summary>
public static class WrappedHabits
{
    public static IReadOnlyList<WrappedHabit> For(WrappedReport report)
    {
        var habits = new List<WrappedHabit>();
        if (report.PremiereTitle is { Episodes: >= 2 and var aired } premiere)
            habits.Add(new("premiere", T("web.wrapped.habits.premiere.label", "Watched on air day"),
                T("web.wrapped.habits.premiere.line", $"You watched {Count(aired)} episodes of {premiere.Title} on the day they aired.", ("title", premiere.Title), ("count", aired)), Item: premiere));
        if (report.SeasonTitle is { } season)
        {
            var (count, number, days) = (season.Episodes ?? 0, Number(report.SeasonNumber ?? 0), DayCount(report.SeasonDays ?? 0));
            habits.Add(new("season", T("web.wrapped.habits.season.label", "Full season run"),
                T("web.wrapped.habits.season.line", $"You finished {season.Title} Season {number} ({(count == 1 ? "1 episode" : Count(count) + " episodes")}) in {days}.",
                    ("title", season.Title), ("season", number), ("count", count), ("days", days)), Item: season));
        }
        if (report.Weekday is >= 1 and <= 7 and var weekday)
        {
            var (day, time) = (WeekdayName(weekday), Duration(report.WeekdaySeconds ?? 0));
            habits.Add(new("weekday", T("web.wrapped.habits.weekday.label", "Most-watched day"),
                T("web.wrapped.habits.weekday.line", $"{day} was your biggest day, with {time} across the year.", ("day", day), ("duration", time)), Figure: day));
        }
        if (report.SeriesSampled is >= 5 and var sampled)
        {
            var total = Number(report.Series ?? 0);
            habits.Add(new("sampler", T("web.wrapped.habits.sampler.label", "One episode each"),
                T("web.wrapped.habits.sampler.line", $"You watched just one episode each of {Count(sampled)} series out of {total} this year.", ("count", sampled), ("total", total)), Figure: Number(sampled)));
        }
        return habits;
    }
}
