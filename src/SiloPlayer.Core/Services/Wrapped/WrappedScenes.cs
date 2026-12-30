using SiloPlayer.Core.Localization;
using static SiloPlayer.Core.Services.Wrapped.WrappedFormat;

namespace SiloPlayer.Core.Services.Wrapped;

/// <summary>What one scene shows, worded and in order; the app draws it.</summary>
public abstract record WrappedBody(string Heading);

/// <param name="Runtime">Null for a year without viewing, which says only the heading.</param>
public sealed record WrappedTimeBody(string Heading, string? Runtime, string? Line, IReadOnlyList<string> Notes) : WrappedBody(Heading);
public sealed record WrappedEvent(string Label, string Date, string? Title);
public sealed record WrappedOriginsBody(string Heading, IReadOnlyList<WrappedEvent> Events) : WrappedBody(Heading);
/// <summary>One title, large, with what is said about it.</summary>
public sealed record WrappedFeatureBody(string Heading, WrappedTitle Item, IReadOnlyList<string> Lines) : WrappedBody(Heading);
public sealed record WrappedTicket(string Text, WrappedTitle? Item);
public sealed record WrappedPairBody(string Heading, IReadOnlyList<WrappedTicket> Tickets, string? Note) : WrappedBody(Heading);
/// <param name="Share">The bar's length against the longest, 0 to 1; null when no title has any time.</param>
public sealed record WrappedRanked(WrappedTitle Item, string Rank, string Detail, double? Share);
public sealed record WrappedRankingBody(string Heading, IReadOnlyList<WrappedRanked> Items) : WrappedBody(Heading);
public sealed record WrappedActorBody(string Heading, string Name, string? PhotoUrl, string Line, IReadOnlyList<WrappedTitle> Works) : WrappedBody(Heading);
public sealed record WrappedStreakBody(string Heading, string Stat, string? Range, int Cells, IReadOnlyList<string> Lines) : WrappedBody(Heading);
/// <param name="Total">"3h 5m total in May", said above the month's title.</param>
/// <param name="Spent">"2h 1m spent on this title".</param>
public sealed record WrappedMonth(string Letter, string Label, double Seconds, double Share, string Total, WrappedTitle? Winner, string? Spent);
/// <param name="Interactive">The months have titles, so their bars choose one.</param>
public sealed record WrappedRhythmBody(string Heading, IReadOnlyList<WrappedMonth> Months, int Peak, bool Interactive, IReadOnlyList<string> Lines) : WrappedBody(Heading);
public sealed record WrappedHabitsBody(string Heading, IReadOnlyList<WrappedHabit> Habits) : WrappedBody(Heading);
public sealed record WrappedStyleBody(string Heading, string Name, string Proof, string Tease, IReadOnlyList<WrappedTitle> Wall) : WrappedBody(Heading);
public sealed record WrappedFinaleBody(string Heading, WrappedCard Card) : WrappedBody(Heading);
public sealed record WrappedPerson(string Name, string Account, string Time);
/// <summary>The server's most active profiles, with the way to all of them.</summary>
public sealed record WrappedAudienceBody(string Heading, IReadOnlyList<WrappedPerson> People, string Link) : WrappedBody(Heading);
/// <summary>One large fact and what is to be said about it.</summary>
public sealed record WrappedStatementBody(string Heading, string Stat, string? Line, string? Note) : WrappedBody(Heading);

/// <param name="Id">The official scene name, which its colours and layout go by.</param>
/// <param name="Backdrop">A still that belongs to the fact on the scene; null leaves it out.</param>
public sealed record WrappedScene(string Id, string? Backdrop, WrappedBody Body);

public sealed record WrappedStat(string Value, string Label);

/// <summary>Everything written on the ticket. It never names a profile, a title or a day, and carries no server branding.</summary>
public sealed record WrappedCard(int Year, string Heading, string Runtime, IReadOnlyList<double> Months, WrappedStat Movies, WrappedStat Episodes,
    WrappedStat Activity, WrappedStat? Record = null, string? Estimate = null, string? WatchingStyle = null)
{
    public string Brand => WrappedScenes.Title;
    public string YearLabel => Number(Year);
    public string? StyleLine => WatchingStyle == null ? null : T("web.wrapped.style.card", $"My watching style: {WatchingStyle}", ("style", WatchingStyle));
    public string Peak => Months.Count == 0 || Months.Max() <= 0 ? "" : WrappedScenes.PeakMonth(Months);
    public IReadOnlyList<WrappedStat> Stats => Record == null ? [Movies, Episodes, Activity] : [Movies, Episodes, Activity, Record];
    public string Privacy => WatchingStyle == null
        ? T("web.wrapped.cardPrivacy", "Includes only the year and summary counts, with no profile names, titles, or viewing dates.")
        : T("web.wrapped.style.cardPrivacy", "Includes only the year, summary counts, a monthly chart, and your watching style. Excludes profile names, titles, and viewing dates.");
    public string FileName => $"silo-wrapped-{Number(Year)}.png";
    /// <summary>The image in words, for a screen reader and for when it could not be drawn.</summary>
    public string Description => string.Join(" · ", new[] { Brand, YearLabel, Heading, Runtime, Estimate, StyleLine, Peak }
        .Concat(Stats.Select(stat => stat.Label + " " + stat.Value)).Where(part => !string.IsNullOrEmpty(part)));
}

/// <summary>The profile's story in its official order (<c>WrappedStory.tsx</c>).</summary>
public static class WrappedScenes
{
    public static string Title => T("web.wrapped.title", "Silo Wrapped");
    public static string Decade(int year) => T("web.wrapped.decade", Number(year) + "s", ("year", Number(year)));

    public static IReadOnlyList<WrappedScene> For(WrappedReport report, int year, WrappedDates dates)
    {
        // JSON arrays may contain nulls even when their element types are non-nullable. No
        // deferred scene (including read-ahead) should encounter those entries.
        report.Imports?.RemoveAll(item => item is null);
        report.TopMovies?.RemoveAll(item => item is null);
        report.TopSeries?.RemoveAll(item => item is null);
        report.MonthlyWinners?.RemoveAll(item => item is null);
        report.ActorWorks?.RemoveAll(item => item is null);
        var scenes = new List<WrappedScene>();
        void Add(string id, WrappedBody body, string? backdrop = null) => scenes.Add(new(id, string.IsNullOrWhiteSpace(backdrop) ? null : backdrop, body));
        var watched = report.WatchSeconds > 0;
        var timeHeading = T("web.wrapped.time", "Time you spent watching");
        var estimate = report.Estimated ? T("web.wrapped.estimated", "Some older watch time is estimated.") : null;
        Add("time", watched
            ? new WrappedTimeBody(timeHeading, Duration(report.WatchSeconds), Plural("web.wrapped.days", report.ActiveDays, "viewing day", "viewing days"),
                [T("web.wrapped.coverage", "Totals count visible, recorded movie and episode streaming only, with imports and offline viewing excluded."), .. estimate == null ? Array.Empty<string>() : [estimate]])
            : new WrappedTimeBody(T("web.wrapped.empty", "No recorded viewing for this year."), null, null, []),
            WrappedArt.ReportTitles(report).FirstOrDefault()?.BackdropUrl);
        if (Origins(report, dates) is { Events.Count: > 0 } origins) Add("origins", origins, report.OriginTitle?.BackdropUrl);
        if (!watched) return scenes;

        var months = Year(report.Months);
        AddTitles(Add, report, dates);
        Add("rhythm", Rhythm(months, report, dates));
        if (report.LatestTitle is { } latest && (report.FirstTitle is not { } first
            || latest.Day != first.Day || latest.Title != first.Title || latest.Year != first.Year || latest.Kind != first.Kind))
            Add("latestTitle", new WrappedFeatureBody(T("web.wrapped.latestTitle", "Latest title of the year"), latest, Lines(dates.Date(latest.Day))), latest.BackdropUrl);

        // Each card already names its own title, so the scene takes the first one's still.
        if (WrappedHabits.For(report) is { Count: >= 2 } habits)
            Add("habits", new WrappedHabitsBody(T("web.wrapped.habits.heading", "Your habits this year"), habits), habits.FirstOrDefault(habit => habit.Item != null)?.Item?.BackdropUrl);
        var style = WrappedStyles.For(report);
        if (style != null)
        {
            var wall = WrappedArt.WallTitles(report);
            Add("style", new WrappedStyleBody(T("web.wrapped.style.heading", "Your watching style"), WrappedStyles.Name(style), WrappedStyles.Proof(style, report), WrappedStyles.Tease(style), wall),
                (WrappedStyles.TitleOf(style, report) ?? wall.LastOrDefault())?.BackdropUrl);
        }
        Add("finale", new WrappedFinaleBody(FinaleHeading, new(year, timeHeading, Duration(report.WatchSeconds), months,
            new(Number(report.Movies), T("web.catalog.mediaType.movies", "Movies")), new(Number(report.Episodes), T("web.catalog.mediaType.episodes", "Episodes")),
            new(Number(report.ActiveDays), T("web.wrapped.cardDays", "Viewing days")),
            report.LongestStreak is > 0 and var record ? new(DayCount(record), T("web.wrapped.streak", "Longest viewing streak")) : null,
            estimate, style == null ? null : WrappedStyles.Name(style))));
        return scenes;
    }

    public static string FinaleHeading => T("web.wrapped.finale", "Year in review");

    /// <summary>Twelve months, whatever the server sent.</summary>
    public static IReadOnlyList<double> Year(IReadOnlyList<double>? months)
        => [.. Enumerable.Range(0, 12).Select(index => months != null && index < months.Count && double.IsFinite(months[index]) ? Math.Max(0, months[index]) : 0)];

    public static string PeakMonth(IReadOnlyList<double> months)
    {
        var max = months.Max();
        var (month, time) = (MonthName(months.ToList().IndexOf(max)), Duration(max));
        return T("web.wrapped.peakMonth", $"The busiest month was {month}, with {time} watched.", ("month", month), ("duration", time));
    }

    public static WrappedRankingBody Ranking(string heading, IReadOnlyList<WrappedTitle> titles)
    {
        var longest = titles.Max(title => title.WatchSeconds ?? 0);
        return new(heading, [.. titles.Select((title, index) => new WrappedRanked(title, Number(index + 1),
            title.Episodes is > 0 and var episodes ? AppStrings.JoinList(Duration(title.WatchSeconds ?? 0), Episodes(episodes)) : Duration(title.WatchSeconds ?? 0),
            longest > 0 ? (title.WatchSeconds ?? 0) / longest : null))]);
    }

    private static void AddTitles(Action<string, WrappedBody, string?> add, WrappedReport report, WrappedDates dates)
    {
        var (movies, series) = (report.TopMovies ?? [], report.TopSeries ?? []);
        if (report.FirstTitle is { } first)
            add("firstTitle", new WrappedFeatureBody(T("web.wrapped.firstTitle", "First title of the year"), first, Lines(dates.Date(first.Day))), first.BackdropUrl);
        var tickets = new List<WrappedTicket>();
        if (report.Movies > 0) tickets.Add(new(Plural("web.wrapped.movies", report.Movies, "movie", "movies"), movies.FirstOrDefault()));
        if (report.Episodes > 0) tickets.Add(new(Episodes(report.Episodes), series.FirstOrDefault()));
        if (tickets.Count > 0)
            add("mix", new WrappedPairBody(T("web.wrapped.mix", "Unique movies and episodes streamed"), tickets,
                T("web.wrapped.mixNote", "Each item counts once when completed or streamed for at least 30 seconds this year.")), movies.FirstOrDefault()?.BackdropUrl);
        if (series.Count > 0) add("topShows", Ranking(T("web.wrapped.topShows", "Top series by watch time"), series), series[0].BackdropUrl);
        if (movies.Count > 0) add("topMovies", Ranking(T("web.wrapped.topMovies", "Top movies by watch time"), movies), movies[0].BackdropUrl);
        if (report.EpisodeRun is { Episodes: > 0 and var inOneDay } run)
            add("episodeRun", new WrappedFeatureBody(T("web.wrapped.episodeRun", "Most distinct episodes of one series in a day"), run,
                [Episodes(inOneDay), .. Lines(dates.Date(run.Day))]), run.BackdropUrl);
        if (report.Rewatch is { Watches: > 0 and var watches } rewatch)
            add("rewatch", new WrappedFeatureBody(T("web.wrapped.rewatch", "Most rewatched movie"), rewatch,
                [Plural("web.wrapped.watches", watches, "separate watch", "separate watches")]), rewatch.BackdropUrl);
        if (!string.IsNullOrWhiteSpace(report.Actor) && report.ActorTitles is > 0 and var appearances)
            add("actor", new WrappedActorBody(T("web.wrapped.actor", "Most often on your screen"), report.Actor,
                string.IsNullOrWhiteSpace(report.ActorPhotoUrl) ? null : report.ActorPhotoUrl,
                T("web.wrapped.actorTitles", appearances == 1 ? "Appeared in 1 title you watched" : $"Appeared in {Count(appearances)} titles you watched", ("count", appearances)),
                report.ActorWorks ?? []), report.ActorWorks?.FirstOrDefault()?.BackdropUrl);
        var taste = new List<WrappedTicket>();
        if (!string.IsNullOrWhiteSpace(report.Genre)) taste.Add(new(report.Genre, report.GenreTitle));
        if (report.Decade is > 0 and var decade) taste.Add(new(Decade(decade), report.DecadeTitle));
        if (taste.Count > 0)
            add("taste", new WrappedPairBody(T("web.wrapped.taste", "Your taste by watch time"), taste, null), (report.GenreTitle ?? report.DecadeTitle)?.BackdropUrl);
        if (report.LongestStreak is > 1 and var days)
            add("streak", Streak(report, days, dates), report.StreakTitle?.BackdropUrl);
    }

    private static WrappedOriginsBody Origins(WrappedReport report, WrappedDates dates)
    {
        var events = (report.Imports ?? []).Select(import =>
        {
            var provider = import.Source switch { "plex" => "Plex", "jellyfin" => "Jellyfin", "emby" => "Emby", var other => other };
            return (At: import.CompletedAt, Event: new WrappedEvent(T("web.wrapped.imported", $"First recorded history imported from {provider}", ("provider", provider)), dates.Date(import.CompletedAt), null));
        }).ToList();
        if (!string.IsNullOrWhiteSpace(report.FirstWatchedAt))
            events.Add((report.FirstWatchedAt, new(T("web.wrapped.first", "First recorded stream on Silo"), dates.Date(report.FirstWatchedAt), report.OriginTitle?.Title)));
        return new(T("web.wrapped.origins", "Where it started"), [.. events.OrderBy(item => item.At, StringComparer.Ordinal).Select(item => item.Event)]);
    }

    private static WrappedStreakBody Streak(WrappedReport report, int days, WrappedDates dates)
    {
        var lines = new List<string>();
        if (report.StreakTitle is { } title)
            lines.Add(T("web.wrapped.streakTitle", $"Most watched during those days: {title.Title}", ("title", title.Title)));
        if (report.UsualHour is { } usual)
        {
            var hour = dates.Hour(usual);
            lines.Add(T("web.wrapped.usualHour", $"Your most common start hour was {hour}.", ("hour", hour)));
        }
        return new(T("web.wrapped.streak", "Longest viewing streak"), Plural("web.wrapped.consecutive", days, "consecutive day", "consecutive days"),
            WrappedDates.TryDay(report.StreakStart, out var start) ? dates.Date(start) + " – " + dates.Date(start.AddDays(days - 1)) : null, Math.Min(14, days), lines);
    }

    private static WrappedRhythmBody Rhythm(IReadOnlyList<double> months, WrappedReport report, WrappedDates dates)
    {
        var lines = new List<string>();
        var interactive = report.MonthlyWinners is { Count: > 0 };
        if (report.BusiestDay is { Length: > 0 } busiest && report.BusiestDaySeconds > 0)
        {
            var (date, time) = (dates.Date(busiest), Duration(report.BusiestDaySeconds));
            lines.Add(T("web.wrapped.peakDay", $"The busiest day was {date}, with {time} watched.", ("date", date), ("duration", time)));
        }
        return Rhythm(interactive ? T("web.wrapped.months", "Most watched each month") : T("web.wrapped.rhythm", "Your year, month by month"), months, report.MonthlyWinners, lines);
    }

    /// <summary>The twelve bars. Without a title for any month they only stand there, and the busiest month is said below them.</summary>
    public static WrappedRhythmBody Rhythm(string heading, IReadOnlyList<double> months, IReadOnlyList<WrappedTitle>? winners, IReadOnlyList<string> lines)
    {
        var max = months.Max();
        var interactive = winners is { Count: > 0 };
        return new(heading, [.. months.Select((seconds, index) =>
        {
            var (name, time) = (MonthName(index), Duration(seconds));
            var winner = winners?.FirstOrDefault(title => title.Month == index + 1);
            var spent = winner?.WatchSeconds is > 0 and var own ? Duration(own) : null;
            return new WrappedMonth(MonthNarrow(index), AppStrings.JoinList(name, time), seconds, max > 0 ? seconds / max : 0,
                T("web.wrapped.monthTotal", $"{time} total in {name}", ("month", name), ("duration", time)), winner,
                spent == null ? null : T("web.wrapped.monthWinner", $"{spent} spent on this title", ("duration", spent)));
        })], months.ToList().IndexOf(max), interactive, interactive || max <= 0 ? lines : [PeakMonth(months), .. lines]);
    }

    private static string Episodes(int count) => Plural("web.wrapped.episodes", count, "episode", "episodes");

    private static string Plural(string key, int count, string one, string other)
        => T(key, count == 1 ? "1 " + one : Count(count) + " " + other, ("count", count));

    private static IReadOnlyList<string> Lines(string line) => line.Length == 0 ? [] : [line];
}
