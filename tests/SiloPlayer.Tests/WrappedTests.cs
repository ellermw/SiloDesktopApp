using System.Net;
using System.Text;
using System.Text.Json;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Services.Wrapped;

namespace SiloPlayer.Tests;

/// <summary>Silo Wrapped (official #7124): the scenes of a year, the watching style, the season and the one-time invitation.</summary>
public sealed class WrappedTests
{
    private const double Hour = 3600;
    private static readonly JsonSerializerOptions Snake = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
    private static readonly AppLocale English = new LocaleService().Create(AppLocaleResolution.Resolve("en", [], "en-US"));

    // The official contract fixture get_wrapped_ok.json at 878cd81c9.
    private const string OfficialReport = """
        {"year":2026,"tz":"UTC","watch_seconds":18000,"estimated":false,"active_days":3,"busiest_day":"2026-02-04","busiest_day_seconds":7200,
         "months":[10800,7200,0,0,0,0,0,0,0,0,0,0],"movies":1,"episodes":3,"first_watched_at":"2025-12-24T18:00:00.000Z",
         "imports":[{"source":"plex","completed_at":"2025-12-24T17:00:00.000Z"}],
         "first_title":{"title":"Glass Harbor","kind":"movie","year":1996,"watch_seconds":10800,"day":"2026-01-02"},
         "latest_title":{"title":"North Relay","kind":"series","year":2025,"watch_seconds":7200,"episodes":3,"day":"2026-02-04"},
         "episode_run":{"title":"North Relay","kind":"series","year":2025,"watch_seconds":7200,"episodes":3,"day":"2026-02-04"},
         "rewatch":{"title":"Glass Harbor","kind":"movie","year":1996,"watch_seconds":10800,"watches":2},
         "top_movies":[{"title":"Glass Harbor","kind":"movie","year":1996,"watch_seconds":10800}],
         "top_series":[{"title":"North Relay","kind":"series","year":2025,"watch_seconds":7200,"episodes":3}],
         "monthly_winners":[{"title":"Glass Harbor","kind":"movie","year":1996,"watch_seconds":10800,"month":1},{"title":"North Relay","kind":"series","year":2025,"watch_seconds":7200,"episodes":3,"month":2}],
         "actor":"Mira Vale","actor_titles":2,"genre":"Drama","decade":1990,"longest_streak":2,"streak_start":"2026-01-02","usual_hour":0}
        """;

    private static WrappedReport Official() => JsonSerializer.Deserialize<WrappedReport>(OfficialReport, Snake)!;
    private static IReadOnlyList<WrappedScene> Scenes(WrappedReport report) => WrappedScenes.For(report, 2026, new WrappedDates());
    private static string Ids(IEnumerable<WrappedScene> scenes) => string.Join(' ', scenes.Select(scene => scene.Id));
    private static T Body<T>(IEnumerable<WrappedScene> scenes, string id) where T : WrappedBody => Assert.IsType<T>(scenes.Single(scene => scene.Id == id).Body);

    // ----- The season (wrappedSeason.ts, SeasonalWrapped.test.tsx) -------------------------------------------------------

    [Theory]
    [InlineData("2028-12-16T23:59:59", null)]
    [InlineData("2028-12-17T00:00:00", 2028)]
    [InlineData("2028-12-31T23:59:59", 2028)]
    [InlineData("2029-01-01T00:00:00", 2028)]
    [InlineData("2029-01-16T23:59:59", 2028)]
    [InlineData("2029-01-17T00:00:00", null)]
    [InlineData("2029-07-01T00:00:00", null)]
    public void TheSameRecapRunsAcrossNewYearForFifteenDatesOnEachSide(string local, int? year)
        => Assert.Equal(year, WrappedSeason.YearFor(DateTime.Parse(local, System.Globalization.CultureInfo.InvariantCulture)));

    // ----- The watching style (wrappedStyle.test.ts) ---------------------------------------------------------------------

    private static string? Style(Action<WrappedReport> habits)
    {
        var report = new WrappedReport { WatchSeconds = 100 * Hour, Movies = 10, Episodes = 50 };
        habits(report);
        return WrappedStyles.For(report);
    }
    private static List<WrappedTitle> Series(double hours) => [new() { Title = "Series", Kind = "series", WatchSeconds = hours * Hour }];
    private static WrappedTitle Run(int episodes) => new() { Title = "Series", Kind = "series", Episodes = episodes };
    private static WrappedTitle Rewatch(int watches) => new() { Title = "Movie", Kind = "movie", Watches = watches };

    [Fact]
    public void TheStyleIsTheHabitThatStandsOutMost()
    {
        Assert.Equal("explorer", Style(r => { r.LongestStreak = 9; r.EpisodeRun = Run(5); r.TopSeries = Series(29); }));
        Assert.Equal("ritual", Style(r => r.LongestStreak = 10));
        Assert.Equal("binger", Style(r => { r.LongestStreak = 11; r.EpisodeRun = Run(9); }));
        Assert.Equal("loyalist", Style(r => r.TopSeries = Series(30)));
        Assert.Equal("cinephile", Style(r => { r.Movies = 30; r.Episodes = 3; }));
        Assert.Equal("oldSoul", Style(r => r.Decade = 1990));
        Assert.Equal("premiere", Style(r => r.PremiereEpisodes = 15));
        Assert.Equal("season", Style(r => r.SeasonTitle = Run(8)));
        Assert.Equal("sampler", Style(r => { r.Series = 20; r.SeriesSampled = 9; }));
        Assert.Equal("explorer", Style(r => { r.Series = 4; r.SeriesSampled = 4; }));
        // A daily viewer's long streak must not hide a rarer habit.
        Assert.Equal("rewatcher", Style(r => { r.LongestStreak = 200; r.Rewatch = Rewatch(6); }));
    }

    [Fact]
    public void VeryLittleViewingHasNoStyleOrAPlainOne()
    {
        Assert.Null(Style(r => { r.WatchSeconds = 4 * Hour; r.LongestStreak = 20; }));
        Assert.Equal("explorer", Style(r => { r.WatchSeconds = 6 * Hour; r.TopSeries = Series(6); }));
        Assert.Equal("explorer", Style(r => { r.Movies = 2; r.Episodes = 0; r.Decade = 1980; }));
    }

    // ----- The scenes ----------------------------------------------------------------------------------------------------

    [Fact]
    public void TheOfficialReportTellsItsStoryInTheOfficialOrder()
    {
        using var _ = AppStrings.UseForCurrentFlow(English);
        var scenes = Scenes(Official());
        Assert.Equal("time origins firstTitle mix topShows topMovies episodeRun rewatch actor taste streak rhythm latestTitle style finale", Ids(scenes));

        var time = Body<WrappedTimeBody>(scenes, "time");
        Assert.Equal(("5h 0m", "3 viewing days", 1), (time.Runtime, time.Line, time.Notes.Count));
        var origins = Body<WrappedOriginsBody>(scenes, "origins");
        Assert.Equal(["First recorded history imported from Plex", "First recorded stream on Silo"], origins.Events.Select(item => item.Label));
        Assert.Equal(["Jan 2, 2026"], Body<WrappedFeatureBody>(scenes, "firstTitle").Lines);
        Assert.Equal(["1 movie", "3 episodes"], Body<WrappedPairBody>(scenes, "mix").Tickets.Select(ticket => ticket.Text));
        Assert.Equal("2h 0m, 3 episodes", Body<WrappedRankingBody>(scenes, "topShows").Items[0].Detail);
        Assert.Equal(["3 episodes", "Feb 4, 2026"], Body<WrappedFeatureBody>(scenes, "episodeRun").Lines);
        Assert.Equal(["2 separate watches"], Body<WrappedFeatureBody>(scenes, "rewatch").Lines);
        Assert.Equal("Appeared in 2 titles you watched", Body<WrappedActorBody>(scenes, "actor").Line);
        Assert.Equal(["Drama", "1990s"], Body<WrappedPairBody>(scenes, "taste").Tickets.Select(ticket => ticket.Text));
        var streak = Body<WrappedStreakBody>(scenes, "streak");
        Assert.Equal(("2 consecutive days", "Jan 2, 2026 – Jan 3, 2026", 2), (streak.Stat, streak.Range, streak.Cells));
        // Midnight is an hour, not a missing one.
        Assert.Matches("^Your most common start hour was 12:00.AM\\.$", Assert.Single(streak.Lines));
        var rhythm = Body<WrappedRhythmBody>(scenes, "rhythm");
        Assert.Equal((true, 0, "Most watched each month"), (rhythm.Interactive, rhythm.Peak, rhythm.Heading));
        Assert.Equal("3h 0m total in January", rhythm.Months[0].Total);
        Assert.Equal("2h 0m spent on this title", rhythm.Months[1].Spent);
        Assert.Equal(["J", "F", "M"], rhythm.Months.Take(3).Select(month => month.Letter));
        Assert.Equal(["The busiest day was Feb 4, 2026, with 2h 0m watched."], rhythm.Lines);
        var card = Body<WrappedFinaleBody>(scenes, "finale").Card;
        Assert.Equal(["1 Movies", "3 Episodes", "3 Viewing days", "2 days Longest viewing streak"], card.Stats.Select(stat => stat.Value + " " + stat.Label));
        Assert.Equal("My watching style: A Little of Everything", card.StyleLine);
        Assert.Equal("silo-wrapped-2026.png", card.FileName);
        Assert.DoesNotContain("Glass Harbor", card.Description);
        Assert.DoesNotContain("North Relay", card.Description);
    }

    [Fact]
    public void AYearWithoutViewingSaysOnlyThatAndWhereItStarted()
    {
        using var _ = AppStrings.UseForCurrentFlow(English);
        var empty = new WrappedReport { Year = 2026, Months = [.. new double[12]] };
        var scene = Assert.Single(Scenes(empty));
        Assert.Equal(new WrappedTimeBody("No recorded viewing for this year.", null, null, []).Heading, scene.Body.Heading);
        Assert.Null(Body<WrappedTimeBody>([scene], "time").Runtime);

        empty.FirstWatchedAt = "2025-02-04T17:00:00.000Z";
        Assert.Equal("time origins", Ids(Scenes(empty)));
    }

    [Fact]
    public void AnOlderReportWithoutHighlightsStillHasTheYearItsRhythmAndItsTicket()
    {
        using var _ = AppStrings.UseForCurrentFlow(English);
        var report = new WrappedReport { WatchSeconds = 600, ActiveDays = 1, Months = [200, 0, 400], Estimated = true };
        var scenes = Scenes(report);
        Assert.Equal("time rhythm finale", Ids(scenes));
        Assert.Contains("Some older watch time is estimated.", Body<WrappedTimeBody>(scenes, "time").Notes);
        var rhythm = Body<WrappedRhythmBody>(scenes, "rhythm");
        Assert.Equal((false, 2, 12), (rhythm.Interactive, rhythm.Peak, rhythm.Months.Count));
        Assert.Equal(["The busiest month was March, with 7m watched."], rhythm.Lines);
        var card = Body<WrappedFinaleBody>(scenes, "finale").Card;
        Assert.Null(card.Record);
        Assert.Null(card.StyleLine);
        Assert.Equal("Some older watch time is estimated.", card.Estimate);
    }

    [Fact]
    public void TheLatestTitleIsLeftOutWhenItIsTheFirst()
    {
        var report = Official();
        report.LatestTitle = new() { Title = "Glass Harbor", Kind = "movie", Year = 1996, Day = "2026-01-02", WatchSeconds = 1 };
        Assert.DoesNotContain("latestTitle", Ids(Scenes(report)));
        report.LatestTitle.Day = "2026-01-03";
        Assert.Contains("latestTitle", Ids(Scenes(report)));
    }

    [Fact]
    public void HabitsNeedTwoAndEachItsOwnThreshold()
    {
        using var _ = AppStrings.UseForCurrentFlow(English);
        var report = Official();
        report.PremiereTitle = Run(1); report.SeriesSampled = 4; report.Series = 12; report.Weekday = 7; report.WeekdaySeconds = 5400;
        Assert.Equal(["weekday"], WrappedHabits.For(report).Select(habit => habit.Id));
        Assert.DoesNotContain("habits", Ids(Scenes(report)));

        report.PremiereTitle = Run(2); report.SeriesSampled = 5; report.SeasonTitle = Run(8); report.SeasonNumber = 2; report.SeasonDays = 3;
        report.SeasonTitle.BackdropUrl = "/still";
        var habits = WrappedHabits.For(report);
        Assert.Equal(["premiere", "season", "weekday", "sampler"], habits.Select(habit => habit.Id));
        Assert.Equal("You watched 2 episodes of Series on the day they aired.", habits[0].Line);
        Assert.Equal("You finished Series Season 2 (8 episodes) in 3 days.", habits[1].Line);
        Assert.Equal(("Sunday", "Sunday was your biggest day, with 1h 30m across the year."), (habits[2].Figure, habits[2].Line));
        Assert.Equal(("5", "You watched just one episode each of 5 series out of 12 total this year.".Replace(" total", "")), (habits[3].Figure, habits[3].Line));
        // The scene takes the first card's still, even where that card has none.
        Assert.Null(Scenes(report).Single(scene => scene.Id == "habits").Backdrop);
    }

    [Fact]
    public void StylesNameTheirProofAndTheWallTakesSixDistinctPosters()
    {
        using var _ = AppStrings.UseForCurrentFlow(English);
        var report = Official();
        report.MonthlyWinners = [.. Enumerable.Range(1, 9).Select(index => new WrappedTitle { Title = "T" + index, Kind = "movie", PosterUrl = "/p" + index, WatchSeconds = index, Month = index })];
        report.TopMovies = [new() { Title = "T9", Kind = "movie", PosterUrl = "/p9", WatchSeconds = 900 }];
        Assert.Equal(["T9", "T8", "T7", "T6", "T5", "T4"], WrappedArt.WallTitles(report).Select(title => title.Title));
        report.SeasonTitle = new() { Title = "Relay", Episodes = 10 }; report.SeasonDays = 1;
        Assert.Equal("You finished a whole season of Relay (10 episodes) in 1 day.", WrappedStyles.Proof("season", report));
        Assert.Equal("You spent more time with titles from the 1990s than any other decade.", WrappedStyles.Proof("oldSoul", report));
        Assert.Equal("You watched Glass Harbor from start to finish 2 times.", WrappedStyles.Proof("rewatcher", report));
        foreach (var style in new[] { "rewatcher", "premiere", "season", "oldSoul", "cinephile", "loyalist", "sampler", "binger", "ritual", "explorer" })
            Assert.All(new[] { WrappedStyles.Name(style), WrappedStyles.Tease(style), WrappedStyles.Proof(style, report) }, text => Assert.DoesNotContain("web.wrapped", text));
    }

    [Theory]
    [InlineData(0, "0s")]
    [InlineData(29.2, "30s")]
    [InlineData(60, "1m")]
    [InlineData(3599, "1h 0m")]
    [InlineData(90 * 60, "1h 30m")]
    [InlineData(4_335_000, "1204h 10m")]
    public void DurationsReadAsTheAppWritesRuntimes(double seconds, string expected)
    {
        using var _ = AppStrings.UseForCurrentFlow(English);
        Assert.Equal(expected, WrappedFormat.Duration(seconds));
    }

    [Fact]
    public void MonthsStayGregorianAndSpeakTheViewersLanguage()
    {
        using (AppStrings.UseForCurrentFlow(new LocaleService().Create(AppLocaleResolution.Resolve("de", [], "de-DE"))))
        {
            Assert.Equal(("März", "Montag", "3 Tage"), (WrappedFormat.MonthName(2), WrappedFormat.WeekdayName(1), WrappedFormat.DayCount(3)));
        }
        using (AppStrings.UseForCurrentFlow(new LocaleService().Create(AppLocaleResolution.Resolve("ar", [], "ar-SA"))))
            Assert.Equal("يناير", WrappedFormat.MonthName(0));
    }

    [Theory]
    [InlineData("th-TH")]
    [InlineData("ar-SA")]
    public void TitleAndStreakDatesUseTheGregorianYear(string region)
    {
        using var scope = AppStrings.UseForCurrentFlow(new LocaleService().Create(AppLocaleResolution.Resolve(null, [region], region)));
        var display = (System.Globalization.CultureInfo)AppStrings.FormatCulture.Clone();
        display.DateTimeFormat.Calendar = display.OptionalCalendars.OfType<System.Globalization.GregorianCalendar>().First();
        string Day(int day) => DisplayDateFormatting.Date(new DateTime(2026, 1, day), null, display, AppStrings.Current.LocalizedFormats, medium: true);
        var scenes = Scenes(Official());
        Assert.Equal(Day(2), Assert.Single(Body<WrappedFeatureBody>(scenes, "firstTitle").Lines));
        Assert.Equal(Day(2) + " – " + Day(3), Body<WrappedStreakBody>(scenes, "streak").Range);
        Assert.Equal("2026-01-02", new WrappedDates("YYYY-MM-DD").Date("2026-01-02"));
    }

    [Fact]
    public void NullListEntriesNeverReachSceneRendering()
    {
        var report = JsonSerializer.Deserialize<WrappedReport>("""
            {"year":2026,"watch_seconds":3600,"actor":"Mira","actor_titles":2,"actor_works":[null,{"title":"Still here"}],
             "top_movies":[null],"top_series":[null],"monthly_winners":[null],"imports":[null]}
            """, Snake)!;
        var scenes = Scenes(report);
        Assert.Equal("Still here", Assert.Single(Body<WrappedActorBody>(scenes, "actor").Works).Title);
        Assert.False(Body<WrappedRhythmBody>(scenes, "rhythm").Interactive);
    }

    // ----- Sizes ---------------------------------------------------------------------------------------------------------

    [Fact]
    public void ScenesScaleWithTheWindowAndAWideShortWindowGoesByItsHeight()
    {
        var wide = new WrappedMetrics(1440, 900);
        Assert.Equal((14.4, 72d, 72d * 1.1), (wide.Unit, wide.Heading, wide.Edge), new Near());
        var shallow = new WrappedMetrics(1920, 720);
        Assert.Equal(11.52, shallow.Unit, 6);
        var narrow = new WrappedMetrics(700, 900);
        Assert.True(narrow.Narrow);
        Assert.False(new WrappedMetrics(701, 900).Narrow);
        Assert.Equal((7d, 23.2, 1.85 * 16), (narrow.Unit, narrow.Edge, narrow.Clamp(1.85, 5 * 5, 5.5)), new Near());
        Assert.Equal((564 * 1.78, 32 * 9d), (wide.Ticket, new WrappedMetrics(420, 900).Ticket + (288 - 342)), new NearPair());
        Assert.Equal([1, .68, .46], new[] { new string('a', 22), new string('a', 23), new string('a', 45) }.Select(WrappedMetrics.Fit));
    }

    private sealed class Near : IEqualityComparer<(double, double, double)>
    {
        public bool Equals((double, double, double) x, (double, double, double) y) => Math.Abs(x.Item1 - y.Item1) + Math.Abs(x.Item2 - y.Item2) + Math.Abs(x.Item3 - y.Item3) < .001;
        public int GetHashCode((double, double, double) obj) => 0;
    }
    private sealed class NearPair : IEqualityComparer<(double, double)>
    {
        public bool Equals((double, double) x, (double, double) y) => Math.Abs(x.Item1 - y.Item1) + Math.Abs(x.Item2 - y.Item2) < .001;
        public int GetHashCode((double, double) obj) => 0;
    }

    // ----- Requests ------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task TheReportIsReadForItsYearAndZone()
    {
        using var server = new Server { Answer = _ => Server.Json(OfficialReport) };
        var api = new WrappedApi(server.Client);
        var report = await api.GetReportAsync(api.Capture(), 2026, "America/New_York");
        Assert.Equal("GET /api/v2/history/wrapped?year=2026&tz=America%2FNew_York", Assert.Single(server.Sent).Line);
        Assert.Equal(("Glass Harbor", 0), (report.FirstTitle!.Title, report.UsualHour));
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"year":2025,"watch_seconds":3600}""")]
    public async Task AReportWithoutTheRequestedYearIsRefused(string json)
    {
        using var server = new Server { Answer = _ => Server.Json(json) };
        var api = new WrappedApi(server.Client);
        await Assert.ThrowsAsync<InvalidDataException>(() => api.GetReportAsync(api.Capture(), 2026, "UTC"));
    }

    [Fact]
    public async Task AReportHeldAcrossAPermissionChangeIsRefused()
    {
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var server = new Server { Before = _ => held.Task, Answer = _ => Server.Json(OfficialReport) };
        var api = new WrappedApi(server.Client);
        var access = api.Capture();
        var report = api.GetReportAsync(access, 2026, "UTC");
        Assert.Single(server.Sent);
        server.Client.InvalidateAccessContext();
        held.SetResult();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => report);
        Assert.Equal(access.Identity, api.Capture().Identity);
        Assert.False(access.IsCurrent);
    }

    [Fact]
    public async Task OnlyTransportCatchUpPreservesPendingAndCachedCapabilities()
    {
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var server = new Server { Before = _ => held.Task, Answer = _ => Server.Json("""{"state":"available","allowed":true}""") };
        var api = new WrappedApi(server.Client);
        var pending = api.GetCapabilitiesAsync(api.Capture());
        Assert.True(server.Client.TryInvalidateAccessContext(server.Client.CaptureContext(), out _, transportCatchUp: true));
        var shared = api.GetCapabilitiesAsync(api.Capture());
        Assert.Single(server.Sent);
        server.Client.InvalidateAccessContext();
        server.Before = null;
        var current = api.Capture();
        var fresh = api.GetCapabilitiesAsync(current);
        held.SetResult();
        Assert.False((await pending).CanOpen);
        Assert.False((await shared).CanOpen);
        Assert.True((await fresh).CanOpen);
        Assert.True(server.Client.TryInvalidateAccessContext(server.Client.CaptureContext(), out _, transportCatchUp: true));
        Assert.True((await api.GetCapabilitiesAsync(api.Capture())).CanOpen);
        Assert.Equal(2, server.Sent.Count);
        server.Client.InvalidateAccessContext();
        server.Answer = _ => Server.Json("""{"state":"available","allowed":false}""");
        Assert.False((await api.GetCapabilitiesAsync(current)).CanOpen);
        Assert.False((await api.GetCapabilitiesAsync(api.Capture())).CanOpen);
        Assert.Equal(3, server.Sent.Count);
    }

    [Fact]
    public async Task AReportForAnotherProfileIsRefused()
    {
        using var server = new Server();
        var api = new WrappedApi(server.Client);
        var access = api.Capture();
        server.Answer = _ => { server.Client.SetProfile("other"); return Server.Json(OfficialReport); };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => api.GetReportAsync(access, 2026, "UTC"));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => api.GetReportAsync(access, 2026, "UTC"));
        Assert.Single(server.Sent);
    }

    [Theory]
    [InlineData("""{"revision":"1","state":"available","allowed":true,"invitations":true}""", true, true)]
    [InlineData("""{"revision":"1","state":"available","allowed":true}""", true, false)]
    [InlineData("""{"revision":"1","state":"available","allowed":false,"invitations":true}""", false, false)]
    [InlineData("""{"revision":"1","state":"unsupported","allowed":true}""", false, false)]
    [InlineData("""{"items":[]}""", false, false)]
    public async Task TheCapabilityDecidesWhatIsOffered(string answer, bool open, bool invite)
    {
        using var server = new Server { Answer = _ => Server.Json(answer) };
        var api = new WrappedApi(server.Client);
        var capability = await api.GetCapabilitiesAsync(api.Capture());
        Assert.Equal((open, invite), (capability.CanOpen, capability.CanInvite));
    }

    [Theory]
    [InlineData(404, 1)]
    [InlineData(501, 1)]
    [InlineData(500, 2)]
    public async Task AServerWithoutWrappedOffersNothingAndIsNotAskedAgain(int status, int reads)
    {
        using var server = new Server { Answer = _ => Server.Json("{\"status\":" + status + "}", (HttpStatusCode)status) };
        var api = new WrappedApi(server.Client);
        Assert.False((await api.GetCapabilitiesAsync(api.Capture())).CanOpen);
        Assert.False((await api.GetCapabilitiesAsync(api.Capture())).CanOpen);
        Assert.Equal(reads, server.Sent.Count);
    }

    // ----- The invitation (SeasonalWrapped.test.tsx) ---------------------------------------------------------------------

    private static WrappedInvitations Season(Server server, DateTime? now = null) => new(new WrappedApi(server.Client), () => now ?? new DateTime(2026, 12, 20, 12, 0, 0), () => "Europe/Berlin");

    [Fact]
    public async Task AClaimSendsExactlyItsThreeMembersAndIsNeverSentTwice()
    {
        using var server = new Server { Answer = _ => Server.Json("""{"state":"prompt"}""") };
        var invitations = Season(server);
        var access = new WrappedApi(server.Client).Capture();
        var answers = await Task.WhenAll(invitations.ClaimAsync(access, false, 2026), invitations.ClaimAsync(access, false, 2026));
        Assert.Contains(WrappedInvitationState.Prompt, answers);
        Assert.Equal(WrappedInvitationState.Prompt, await invitations.ClaimAsync(access, false, 2026));
        var sent = Assert.Single(server.Sent);
        Assert.Equal("POST /api/v2/history/wrapped/invitation", sent.Line);
        using var body = JsonDocument.Parse(sent.Body);
        Assert.Equal(["action:claim", "tz:Europe/Berlin", "year:2026"], body.RootElement.EnumerateObject().Select(member => member.Name + ":" + member.Value).Order());
    }

    [Theory]
    [InlineData(401)]
    [InlineData(403)]
    [InlineData(500)]
    [InlineData(503)]
    public async Task ARefusedClaimIsNotRepeatedNotEvenAfterATokenRefresh(int status)
    {
        using var server = new Server { Answer = _ => Server.Json("{\"status\":" + status + "}", (HttpStatusCode)status) };
        var refreshes = 0;
        server.Client.SetAccessToken("first");
        server.Client.SetTokenRefresher(_ => { refreshes++; server.Client.SetAccessToken("second"); return Task.FromResult(true); });
        var invitations = Season(server);
        var access = new WrappedApi(server.Client).Capture();
        Assert.Equal(WrappedInvitationState.Hidden, await invitations.ClaimAsync(access, false, 2026));
        Assert.Equal(WrappedInvitationState.Hidden, await invitations.ClaimAsync(access, false, 2026));
        Assert.Single(server.Sent);
        Assert.Equal(0, refreshes);
    }

    [Fact]
    public async Task AReplacedProofOrProfileOrAnEndedSeasonSendsNoClaim()
    {
        using var server = new Server { Answer = _ => Server.Json("""{"state":"prompt"}""") };
        server.Client.SetProfile("me", "proof-1");
        var stale = new WrappedApi(server.Client).Capture();
        server.Client.SetProfile("me", "proof-2", keepIdentity: true);
        Assert.Equal(WrappedInvitationState.Unasked, await Season(server).ClaimAsync(stale, false, 2026));
        var access = new WrappedApi(server.Client).Capture();
        Assert.Equal(WrappedInvitationState.Unasked, await Season(server, new DateTime(2027, 1, 17)).ClaimAsync(access, false, 2026));
        Assert.Equal(WrappedInvitationState.Unasked, await Season(server, new DateTime(2026, 12, 16)).ClaimAsync(access, false, 2026));
        Assert.Empty(server.Sent);
        // The access token may have been replaced meanwhile: the profile is the same.
        server.Client.SetAccessToken("rotated");
        Assert.Equal(WrappedInvitationState.Prompt, await Season(server, new DateTime(2027, 1, 10)).ClaimAsync(access, false, 2026));
    }

    [Theory]
    [InlineData(200, WrappedInvitationState.Prompt)]
    [InlineData(503, WrappedInvitationState.Hidden)]
    public async Task SwitchingProfilesPreservesTheClaimOnlyWithinItsSession(int status, WrappedInvitationState expected)
    {
        using var server = new Server { Answer = _ => Server.Json("""{"state":"prompt"}""", (HttpStatusCode)status) };
        var invitations = Season(server);
        var api = new WrappedApi(server.Client);
        var original = api.Capture();
        Assert.Equal(expected, await invitations.ClaimAsync(original, false, 2026));
        server.Client.SetProfile("other");
        Assert.Equal(WrappedInvitationState.Unasked, invitations.StateOf(api.Capture(), false, 2026));
        server.Client.SetProfile("me");
        invitations.Hide(original, false, 2026);
        Assert.Equal(expected, await invitations.ClaimAsync(api.Capture(), false, 2026));
        Assert.Single(server.Sent);
        server.Client.BeginAuthenticationSession("different-session");
        server.Client.SetProfile("me");
        Assert.Equal(WrappedInvitationState.Unasked, invitations.StateOf(api.Capture(), false, 2026));
    }

    [Fact]
    public async Task AClaimWonDuringAPermissionChangeWaitsForFreshAccess()
    {
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var server = new Server { Before = _ => held.Task, Answer = _ => Server.Json("""{"state":"prompt"}""") };
        var invitations = Season(server);
        var api = new WrappedApi(server.Client);
        var old = api.Capture();
        var claim = invitations.ClaimAsync(old, false, 2026);
        server.Client.InvalidateAccessContext();
        held.SetResult();
        Assert.NotEqual(WrappedInvitationState.Prompt, await claim);
        Assert.Equal(WrappedOfferStep.Done, new WrappedOffer(invitations, old, false, 2026).Look(true));
        Assert.Equal(WrappedInvitationState.Prompt, await invitations.ClaimAsync(api.Capture(), false, 2026));
        Assert.Single(server.Sent);
    }

    [Fact]
    public async Task OpeningTheRecapByHandAnswersTheInvitationEvenDuringTheClaim()
    {
        using var server = new Server();
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        server.Before = sent => sent.Body.Contains("claim", StringComparison.Ordinal) ? held.Task : Task.CompletedTask;
        server.Answer = sent => Server.Json(sent.Body.Contains("claim", StringComparison.Ordinal) ? """{"state":"prompt"}""" : """{"state":"hidden"}""");
        var invitations = Season(server);
        var access = new WrappedApi(server.Client).Capture();
        var claim = invitations.ClaimAsync(access, false, 2026);
        await invitations.DismissAsync(access, false, 2026);
        held.SetResult();
        Assert.Equal(WrappedInvitationState.Hidden, await claim);
        Assert.Equal(["claim", "dismiss"], server.Sent.Select(sent => JsonDocument.Parse(sent.Body).RootElement.GetProperty("action").GetString()));
    }

    [Fact]
    public async Task TheCardWaitsForAQuietWindowBeforeAskingAndAgainBeforeShowing()
    {
        using var server = new Server { Answer = _ => Server.Json("""{"state":"prompt"}""") };
        var invitations = Season(server);
        var access = new WrappedApi(server.Client).Capture();
        var offer = new WrappedOffer(invitations, access, false, 2026);
        Assert.Equal(WrappedOfferStep.Wait, offer.Look(quiet: false));
        Assert.Equal(WrappedOfferStep.Wait, offer.Look(quiet: true));
        // A dialog came and went: the wait starts again.
        Assert.Equal(WrappedOfferStep.Wait, offer.Look(quiet: false));
        Assert.Equal(WrappedOfferStep.Wait, offer.Look(quiet: true));
        Assert.Equal(WrappedOfferStep.Claim, offer.Look(quiet: true));
        Assert.Empty(server.Sent);
        await invitations.ClaimAsync(access, false, 2026);
        Assert.Equal(WrappedOfferStep.Wait, offer.Look(quiet: false));
        Assert.Equal(WrappedOfferStep.Wait, offer.Look(quiet: true));
        Assert.Equal(WrappedOfferStep.Show, offer.Look(quiet: true));
        // Home was left and opened again before the card could show: the won prompt is still there, and is not asked for again.
        var again = new WrappedOffer(invitations, access, false, 2026);
        again.Look(true);
        Assert.Equal(WrappedOfferStep.Show, again.Look(true));
        invitations.Hide(access, false, 2026);
        Assert.Equal(WrappedOfferStep.Done, again.Look(true));
        Assert.Single(server.Sent);
    }

    [Theory]
    [InlineData("""{"tour_id":"t","done":true}""", true)]
    [InlineData("""{"tour_id":"t","done":false}""", false)]
    public async Task TheInvitationFollowsTheWebsIntroduction(string answer, bool done)
    {
        using var server = new Server { Answer = _ => Server.Json(answer) };
        var api = new WrappedApi(server.Client);
        Assert.Equal(done, await api.IsIntroducedAsync(api.Capture()));
        Assert.Equal("GET /api/v2/onboarding/state", Assert.Single(server.Sent).Line);
    }

    private sealed record Sent(string Line, string Body);

    private sealed class Server : HttpMessageHandler
    {
        internal Server()
        {
            Client = new SiloApiClient(new HttpClient(this));
            Client.SetBaseUrl("https://wrapped.invalid");
            Client.SetProfile("me");
        }

        internal SiloApiClient Client { get; }
        internal List<Sent> Sent { get; } = [];
        internal Func<Sent, HttpResponseMessage> Answer { get; set; } = _ => Json("{}");
        internal Func<Sent, Task>? Before { get; set; }

        internal static HttpResponseMessage Json(string json, HttpStatusCode status = HttpStatusCode.OK)
            => new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var sent = new Sent(request.Method + " " + request.RequestUri!.PathAndQuery, request.Content == null ? "" : await request.Content.ReadAsStringAsync(ct));
            lock (Sent) Sent.Add(sent);
            if (Before != null) await Before(sent);
            return Answer(sent);
        }
    }
}
