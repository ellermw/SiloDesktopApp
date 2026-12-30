using System.Net;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Models.Admin;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Admin;
using SiloPlayer.Core.Services.Wrapped;

namespace SiloPlayer.Tests;

/// <summary>Server Wrapped (official #7124): the year's Insights reads, their one snapshot and the scenes told from it.</summary>
public sealed class ServerWrappedTests
{
    private static readonly AppLocale English = new LocaleService().Create(AppLocaleResolution.Resolve("en", [], "en-US"));

    private static ServerWrappedSnapshot Year() => new(2026, new()
    {
        BucketUnit = "month",
        Buckets = [new() { LabelDate = "2026-01-01", WatchSeconds = 7200 }, new() { LabelDate = "2026-03-01", WatchSeconds = 10800 }],
        Summary = new() { WatchSeconds = 18000, MeasuredWatchSeconds = 17000, Movies = 1, Episodes = 1204, PeakConcurrentStreams = 3, PeakConcurrentAt = "2026-10-18T01:12:00.000Z" },
        PeakStreams = [new() { Date = "2026-10-18", PeakStreams = 3 }, new() { Date = "2026-10-19", PeakStreams = 1 }],
        Heatmap = [new() { DayOfWeek = 6, Hour = 21, WatchSeconds = 900 }, new() { DayOfWeek = 2, Hour = 20, WatchSeconds = 900 }, new() { DayOfWeek = 2, Hour = 8, WatchSeconds = 900 }, new() { DayOfWeek = 0, Hour = 1, WatchSeconds = 0 }],
    }, new()
    {
        ActiveProfiles = 7,
        TopProfiles = [.. Enumerable.Range(1, 6).Select(index => new AdminInsightsTopProfile { ProfileName = "P" + index, Username = "u" + index, WatchSeconds = 3600 * index })],
    }, new()
    {
        Sort = "watch_time",
        Movies = [new() { Title = "Glass Harbor", Kind = "movie", Year = 1996, WatchSeconds = 7200 }, new() { Title = " ", WatchSeconds = 9 }, new() { Title = "Unwatched" }],
        Shows = [new() { Title = "North Relay", Kind = "series", WatchSeconds = 10800, Episodes = 3 }],
    });

    private static T Body<T>(IEnumerable<WrappedScene> scenes, string id) where T : WrappedBody => Assert.IsType<T>(scenes.Single(scene => scene.Id == id).Body);

    [Fact]
    public void TheServersYearIsToldInTheOfficialOrder()
    {
        using var _ = AppStrings.UseForCurrentFlow(English);
        var scenes = ServerWrappedScenes.For(Year(), new());
        Assert.Equal("time audience mix topMovies topShows peak busiest rhythm finale", string.Join(' ', scenes.Select(scene => scene.Id)));
        Assert.All(scenes, scene => Assert.Null(scene.Backdrop));
        var time = Body<WrappedTimeBody>(scenes, "time");
        Assert.Equal(("Watch time across all profiles", "5h 0m", "7 active profiles"), (time.Heading, time.Runtime, time.Line));
        Assert.Equal(["Server totals count all recorded sessions, including items no longer in personal History.", "Some older watch time is estimated."], time.Notes);
        var audience = Body<WrappedAudienceBody>(scenes, "audience");
        Assert.Equal(["P1", "P2", "P3", "P4", "P5"], audience.People.Select(person => person.Name));
        Assert.Equal(["1 movie play", "1,204 episode plays"], Body<WrappedPairBody>(scenes, "mix").Tickets.Select(ticket => ticket.Text));
        Assert.Equal(["Glass Harbor"], Body<WrappedRankingBody>(scenes, "topMovies").Items.Select(item => item.Item.Title));
        Assert.Equal("3h 0m, 3 episodes", Body<WrappedRankingBody>(scenes, "topShows").Items[0].Detail);
        var peak = Body<WrappedStatementBody>(scenes, "peak");
        Assert.Equal("3 simultaneous streams", peak.Stat);
        // The moment is told in UTC, as the samples are kept.
        Assert.Matches("^Oct 18, 2026, 1:12.AM UTC$", peak.Line);
        Assert.Equal("2 UTC days with server samples. Sampling can miss brief peaks.", peak.Note);
        // Equal hours: the earlier weekday, then the earlier hour.
        Assert.Matches("^Wednesday 8:00.AM$", Body<WrappedStatementBody>(scenes, "busiest").Stat);
        var rhythm = Body<WrappedRhythmBody>(scenes, "rhythm");
        Assert.Equal((false, 2, "Watch time by month"), (rhythm.Interactive, rhythm.Peak, rhythm.Heading));
        var card = Body<WrappedFinaleBody>(scenes, "finale").Card;
        Assert.Equal(["1 Movie plays", "1204 Episode plays", "7 Active profiles", "3 Peak simultaneous streams"], card.Stats.Select(stat => stat.Value + " " + stat.Label));
        Assert.Null(card.StyleLine);
        Assert.DoesNotContain("P1", card.Description);
    }

    [Fact]
    public void WhatTheServerDoesNotKnowHasNoScene()
    {
        using var _ = AppStrings.UseForCurrentFlow(English);
        var year = Year();
        year.Activity.PeakStreams = []; year.Activity.Heatmap = []; year.Activity.Summary.Movies = year.Activity.Summary.Episodes = 0; year.People.TopProfiles = [];
        var scenes = ServerWrappedScenes.For(year with { Titles = null }, new());
        Assert.Equal("time rhythm finale", string.Join(' ', scenes.Select(scene => scene.Id)));
        Assert.Null(Body<WrappedFinaleBody>(scenes, "finale").Card.Record);
        // A ranking by plays is not a ranking by watch time.
        year = Year(); year.Titles!.Sort = "plays";
        Assert.DoesNotContain(ServerWrappedScenes.For(year, new()), scene => scene.Id is "topMovies" or "topShows");
        year.Activity.Summary.WatchSeconds = 0;
        Assert.Equal("No recorded viewing for this year.", Assert.Single(ServerWrappedScenes.For(year, new())).Body.Heading);
    }

    [Fact]
    public void AYearIsReadWholeAndInItsZone()
    {
        var window = ServerWrappedReads.Window(2026, "America/New_York");
        const string scope = "?range=custom&tz=America%2FNew_York&from_date=2026-01-01&to_date=2026-12-31";
        Assert.Equal("/api/v2/admin/insights/activity" + scope, AdminInsightsApi.ActivityPath(window));
        Assert.Equal("/api/v2/admin/insights/titles" + scope + "&sort=watch_time&limit=3", AdminInsightsApi.TitlesPath(window, AdminInsightsTitleSort.WatchTime, 3));
        Assert.StartsWith("/api/v2/admin/insights/people" + scope, AdminInsightsApi.PeoplePath(window, new() { Limit = 1 }));
    }

    [Fact]
    public async Task ARetryReadsOnlyWhatFailedAndATitlesFailureOnlyLeavesTheirScenesOut()
    {
        using var kit = AdminMonitorKit.Create();
        using var authority = new AdminMonitorAuthority(kit.Client, kit.Auth);
        var reads = new List<string>();
        var people = false;
        kit.Http.Respond = (request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath.Split('/')[^1];
            lock (reads) reads.Add(path);
            return Task.FromResult(path == "people" && !people || path == "titles" ? new HttpResponseMessage(HttpStatusCode.InternalServerError) { Content = new StringContent("{\"status\":500}") }
                : AdminMonitorKit.Json(path == "people" ? AdminInsightsWire.People : AdminInsightsWire.Activity));
        };
        using var lease = authority.Capture();
        var year = new ServerWrappedReads(new AdminInsightsApi(kit.Client));
        await Assert.ThrowsAsync<ApiException>(() => year.ReadAsync(lease, 2026, "UTC", titles: true));
        Assert.Contains("activity", reads);
        reads.Clear();
        people = true;
        var snapshot = await year.ReadAsync(lease, 2026, "UTC", titles: true);
        Assert.DoesNotContain("activity", reads);
        Assert.Contains("people", reads);
        Assert.Null(snapshot.Titles);
        reads.Clear();
        await year.ReadAsync(lease, 2025, "UTC", titles: false);
        Assert.Equal(["activity", "people"], reads.Distinct().Order());
    }

    [Fact]
    public async Task RetryKeepsSuccessfulRankingsOnlyForTheOriginalAuthority()
    {
        using var kit = AdminMonitorKit.Create();
        using var authority = new AdminMonitorAuthority(kit.Client, kit.Auth);
        var titles = 0;
        var failPeople = true;
        kit.Http.Respond = (request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath.Split('/')[^1];
            if (path == "titles") Interlocked.Increment(ref titles);
            if (path == "people" && failPeople)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError) { Content = new StringContent("{\"status\":500}") });
            return Task.FromResult(AdminMonitorKit.Json(path switch
            {
                "people" => AdminInsightsWire.People,
                "titles" => AdminInsightsWire.Titles,
                _ => AdminInsightsWire.Activity,
            }));
        };
        using var lease = authority.Capture();
        var reads = new ServerWrappedReads(new AdminInsightsApi(kit.Client));
        await Assert.ThrowsAsync<ApiException>(() => reads.ReadAsync(lease, 2026, "UTC", titles: true));
        failPeople = false;
        var snapshot = await reads.ReadAsync(lease, 2026, "UTC", titles: true);
        Assert.NotNull(snapshot.Titles);
        Assert.Equal(1, titles);

        authority.Retire();
        await Assert.ThrowsAsync<MonitorAuthorityRetiredException>(() => reads.ReadAsync(lease, 2026, "UTC", titles: true));
        using var renewed = authority.Capture();
        var next = await reads.ReadAsync(renewed, 2026, "UTC", titles: true);
        Assert.Equal(2, titles);
        Assert.NotSame(snapshot.Activity, next.Activity);
        Assert.NotSame(snapshot.People, next.People);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AClaimThatOutlivesItsLeaseKeepsThePromptForTheNextVisit(bool refreshAccess)
    {
        using var kit = AdminMonitorKit.Create();
        using var authority = new AdminMonitorAuthority(kit.Client, kit.Auth);
        var sent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var answer = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        kit.Http.Respond = (_, _) => { sent.SetResult(); return answer.Task; };
        var api = new WrappedApi(kit.Client);
        var invitations = new WrappedInvitations(api, () => new DateTime(2027, 1, 3), () => "UTC");
        using var lease = authority.Capture();
        var access = api.Capture(lease);
        var claim = invitations.ClaimAsync(access, server: true, 2026);
        await sent.Task.WaitAsync(TimeSpan.FromSeconds(5));
        if (refreshAccess) kit.Client.InvalidateAccessContext();
        else lease.Dispose();
        answer.SetResult(AdminMonitorKit.Json("""{"state":"prompt"}"""));

        Assert.Equal(WrappedInvitationState.Prompt, await claim);
        Assert.Equal(WrappedOfferStep.Done, new WrappedOffer(invitations, access, true, 2026).Look(true));
        using var renewed = authority.Capture();
        var next = api.Capture(renewed);
        Assert.Equal(WrappedInvitationState.Prompt, invitations.StateOf(next, server: true, 2026));
        var offer = new WrappedOffer(invitations, next, true, 2026);
        Assert.Equal(WrappedOfferStep.Wait, offer.Look(true));
        Assert.Equal(WrappedOfferStep.Show, offer.Look(true));
        Assert.Single(kit.Http.Requests);
    }

    [Fact]
    public async Task TheServersInvitationGoesToItsOwnRoute()
    {
        var sent = new List<string>();
        using var http = new HttpClient(new Recorder(sent));
        var client = new SiloApiClient(http);
        client.SetBaseUrl("https://wrapped.invalid");
        client.SetProfile("primary");
        var api = new WrappedApi(client);
        var invitations = new WrappedInvitations(api, () => new DateTime(2027, 1, 3), () => "UTC");
        var access = api.Capture();
        Assert.Equal(WrappedInvitationState.Prompt, await invitations.ClaimAsync(access, server: true, 2026));
        Assert.Equal(WrappedInvitationState.Unasked, invitations.StateOf(access, server: false, 2026));
        await invitations.DismissAsync(access, server: true, 2026);
        Assert.Equal(["POST /api/v2/admin/insights/wrapped/invitation claim", "POST /api/v2/admin/insights/wrapped/invitation dismiss"], sent);
    }

    private sealed class Recorder(List<string> sent) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = await request.Content!.ReadAsStringAsync(ct);
            sent.Add(request.Method + " " + request.RequestUri!.AbsolutePath + (body.Contains("claim", StringComparison.Ordinal) ? " claim" : " dismiss"));
            return new(HttpStatusCode.OK) { Content = new StringContent("""{"state":"prompt"}""", System.Text.Encoding.UTF8, "application/json") };
        }
    }
}
