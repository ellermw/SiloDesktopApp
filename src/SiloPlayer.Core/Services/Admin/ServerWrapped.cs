using SiloPlayer.Core.Api;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Models.Admin;
using SiloPlayer.Core.Services.Wrapped;
using static SiloPlayer.Core.Services.Wrapped.WrappedFormat;

namespace SiloPlayer.Core.Services.Admin;

/// <summary>What one year of the whole server is told from. It is read once and does not follow the Insights page's own refreshes.</summary>
public sealed record ServerWrappedSnapshot(int Year, AdminInsightsActivity Activity, AdminInsightsPeople People, AdminInsightsTitles? Titles);

/// <summary>The reads behind Server Wrapped (official <c>ServerWrapped.tsx</c>): the existing Insights reads over one calendar year.</summary>
public sealed class ServerWrappedReads(AdminInsightsApi api)
{
    private sealed class Reads(MonitorAuthorityLease lease, int year, string tz)
    {
        public bool Matches(MonitorAuthorityLease owner, int requestedYear, string zone) =>
            lease.Owner == owner.Owner && lease.Epoch == owner.Epoch && year == requestedYear && tz == zone;
        public AdminInsightsActivity? Activity;
        public AdminInsightsPeople? People;
        public AdminInsightsTitles? Titles;
    }

    private Reads? _current;

    /// <summary>A whole calendar year, so that the activity comes by month even in January.</summary>
    public static AdminInsightsWindow Window(int year, string tz) => new()
    {
        Range = AdminInsightsRange.Custom, FromDate = $"{year:0000}-01-01", ToDate = $"{year:0000}-12-31", Tz = tz,
    };

    /// <summary>
    /// Activity and people are needed, the titles are not: a server without them, or a read that fails, only leaves their scenes
    /// out. After a failure the next call reads only what is missing.
    /// </summary>
    public async Task<ServerWrappedSnapshot> ReadAsync(MonitorAuthorityLease lease, int year, string tz, bool titles, CancellationToken ct = default)
    {
        lease.ThrowIfRetired();
        ct.ThrowIfCancellationRequested();
        // Keep completions in their original snapshot even if the viewer switches years while a read finishes.
        if (_current is not { } reads || !reads.Matches(lease, year, tz)) _current = reads = new(lease, year, tz);
        var window = Window(year, tz);
        var activity = reads.Activity is { } heldActivity ? Task.FromResult(heldActivity) : api.GetActivityAsync(lease, window, ct: ct);
        var people = reads.People is { } heldPeople ? Task.FromResult(heldPeople) : api.GetPeopleAsync(lease, window, new() { Limit = 1 }, ct: ct);
        var ranking = titles && reads.Titles == null ? RankingAsync(lease, window, ct) : Task.FromResult(titles ? reads.Titles : null);
        try { await Task.WhenAll(activity, people, ranking).ConfigureAwait(false); }
        finally
        {
            if (lease.IsCurrent && !ct.IsCancellationRequested)
            {
                if (activity.IsCompletedSuccessfully) reads.Activity = activity.Result;
                if (people.IsCompletedSuccessfully) reads.People = people.Result;
                if (ranking.IsCompletedSuccessfully && ranking.Result != null) reads.Titles = ranking.Result;
            }
        }
        lease.ThrowIfRetired();
        ct.ThrowIfCancellationRequested();
        return new(year, activity.Result, people.Result, ranking.Result);
    }

    private async Task<AdminInsightsTitles?> RankingAsync(MonitorAuthorityLease lease, AdminInsightsWindow window, CancellationToken ct)
    {
        try { return await api.GetTitlesAsync(lease, window, AdminInsightsTitleSort.WatchTime, 3, ct: ct).ConfigureAwait(false); }
        catch (Exception error) when (!ct.IsCancellationRequested && error is ApiException or AdminInsightsUnsupportedException or HttpRequestException or InvalidDataException or IOException or TaskCanceledException) { return null; }
    }
}

/// <summary>The server's story in its official order (<c>ServerWrappedScenes.tsx</c>, <c>addServerScenes</c>).</summary>
public static class ServerWrappedScenes
{
    public static string Title => A("serverTitle");

    public static IReadOnlyList<WrappedScene> For(ServerWrappedSnapshot snapshot, WrappedDates dates)
    {
        var (activity, people, summary) = (snapshot.Activity, snapshot.People, snapshot.Activity.Summary);
        var scenes = new List<WrappedScene>();
        void Add(string id, WrappedBody body) => scenes.Add(new(id, null, body));
        var estimate = summary.MeasuredWatchSeconds < summary.WatchSeconds ? T("web.wrapped.estimated", "Some older watch time is estimated.") : null;
        if (summary.WatchSeconds <= 0)
        {
            Add("time", new WrappedTimeBody(T("web.wrapped.empty", "No recorded viewing for this year."), null, null, []));
            return scenes;
        }
        Add("time", new WrappedTimeBody(A("serverTime"), Duration(summary.WatchSeconds), Counted("profiles", people.ActiveProfiles), estimate == null ? [A("serverCoverage")] : [A("serverCoverage"), estimate]));
        if (people.TopProfiles.Count > 0)
            Add("audience", new WrappedAudienceBody(A("audience"), [.. people.TopProfiles.Take(5).Select(profile => new WrappedPerson(profile.ProfileName, profile.Username, Duration(profile.WatchSeconds)))], A("people")));

        var plays = new List<WrappedTicket>();
        if (summary.Movies > 0) plays.Add(new(Counted("moviePlays", summary.Movies), null));
        if (summary.Episodes > 0) plays.Add(new(Counted("episodePlays", summary.Episodes), null));
        if (plays.Count > 0) Add("mix", new WrappedPairBody(A("mix"), plays, A("mixNote")));
        // An older server may rank by something else than it was asked to.
        if (snapshot.Titles is { Sort: "watch_time" } titles)
        {
            if (Ranked(titles.Movies) is { Count: > 0 } movies) Add("topMovies", WrappedScenes.Ranking(A("topMovies"), movies));
            if (Ranked(titles.Shows) is { Count: > 0 } shows) Add("topShows", WrappedScenes.Ranking(A("topShows"), shows));
        }
        var peak = activity.PeakStreams.Count > 0 && summary.PeakConcurrentStreams > 0;
        if (peak) Add("peak", new WrappedStatementBody(A("peak"), Counted("peakStreams", summary.PeakConcurrentStreams), PeakAt(summary.PeakConcurrentAt, dates), Counted("peakCoverage", activity.PeakStreams.Count)));
        if (activity.Heatmap.Where(cell => cell.WatchSeconds > 0).OrderByDescending(cell => cell.WatchSeconds).ThenBy(cell => cell.DayOfWeek).ThenBy(cell => cell.Hour).FirstOrDefault() is { } busiest)
            Add("busiest", new WrappedStatementBody(A("busiest"), WeekdayName((int)busiest.DayOfWeek + 1) + " " + dates.Hour((int)busiest.Hour), A("busiestNote", ("duration", Duration(busiest.WatchSeconds))), null));

        var months = new double[12];
        foreach (var bucket in activity.Buckets)
            if (bucket.LabelDate.Length >= 7 && int.TryParse(bucket.LabelDate.AsSpan(5, 2), out var month) && month is >= 1 and <= 12) months[month - 1] = bucket.WatchSeconds;
        Add("rhythm", WrappedScenes.Rhythm(A("serverRhythm"), WrappedScenes.Year(months), null, []));
        Add("finale", new WrappedFinaleBody(WrappedScenes.FinaleHeading, new(snapshot.Year, A("serverTime"), Duration(summary.WatchSeconds), WrappedScenes.Year(months),
            new(Number(summary.Movies), A("cardMoviePlays")), new(Number(summary.Episodes), A("cardEpisodePlays")),
            new(Number(people.ActiveProfiles), AdminInsightsText.T("web.admin.insights.people.kpi.activeProfiles")),
            peak ? new(Number(summary.PeakConcurrentStreams), A("peak")) : null, estimate)));
        return scenes;
    }

    /// <summary>The samples are kept by UTC day, so the moment is told in UTC too.</summary>
    private static string? PeakAt(string? value, WrappedDates dates)
        => AdminInsightsRules.TryParseInstant(value, out var at) ? AppStrings.JoinList(dates.Date(at.UtcDateTime), dates.Time(at.UtcDateTime) + " UTC") : null;

    private static List<WrappedTitle> Ranked(IEnumerable<AdminInsightsTitleRow> rows)
        => [.. rows.Where(row => row.WatchSeconds > 0 && !string.IsNullOrWhiteSpace(row.Title)).Take(3).Select(row => new WrappedTitle
        {
            Title = row.Title, Kind = row.Kind, Year = (int?)row.Year, WatchSeconds = row.WatchSeconds, Episodes = (int)row.Episodes,
        })];

    private static string Counted(string key, long count) => A(key, ("count", count), ("count_text", AdminInsightsNumbers.Count(count)));
    private static string A(string key, params (string Name, object? Value)[] values) => AdminInsightsText.T("web.admin.insights.wrapped." + key, values);
}
