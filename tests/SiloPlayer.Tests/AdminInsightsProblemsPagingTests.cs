using System.Globalization;
using System.Text.Json;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Admin;
using SiloPlayer.Core.Services.Admin;
using L = SiloPlayer.Core.Services.Admin.AdminInsightsProblemsList;
using V = SiloPlayer.Core.Services.Admin.AdminInsightsProblemsView;

namespace SiloPlayer.Tests;

/// <summary>
/// Insights Problems paging, distribution and remembered view (official #6431: <c>useProblemPage.ts</c>, <c>problemTimeline.ts</c>,
/// <c>useProblemPreferences.ts</c>). Synthetic values only.
/// </summary>
public sealed class AdminInsightsProblemsPagingTests
{
    private static readonly AdminInsightsWindow Window = new() { Range = AdminInsightsRange.Days30, Tz = "UTC" };

    [Fact]
    public void TheOldReadNeverCarriesTheKindFiltersOrPages()
    {
        var view = new V(PlayMethod: "transcode", ProblemKind: "failed_start", RefusalKind: "policy");
        Assert.Equal("/api/v2/admin/insights/problems?range=30d&tz=UTC&group_by=client&play_method=transcode", AdminInsightsApi.ProblemsPath(Window, view));
    }

    [Fact]
    public void ThePagedReadSendsItsPagesAndKinds()
    {
        var pages = new AdminInsightsProblemsPageRequest(new(10), new(25, "p+2/="), new(100));
        Assert.Equal("/api/v2/admin/insights/problems/page?range=30d&tz=UTC&group_by=device&include_total=true&groups_limit=10" +
            "&problems_limit=25&problems_cursor=p%2B2%2F%3D&refusals_limit=100&problem_kind=problems&refusal_kind=not_supported",
            AdminInsightsApi.ProblemsPagePath(Window, new V("device", ProblemKind: "problems", RefusalKind: "not_supported"), pages));
    }

    [Theory]
    [InlineData("problems", "problems")]
    [InlineData("heavy_buffering", "heavy_buffering")]
    [InlineData("fault", null)]
    [InlineData("", null)]
    public void OnlyTheOfficialProblemKindsAreRead(string value, string? expected) =>
        Assert.Equal(expected, V.Parse(new Dictionary<string, string> { [V.ProblemKindParameter] = value }).ProblemKind);

    [Fact]
    public void ARefusalKindIsOneOfTheThree()
    {
        Assert.Equal("policy", V.Parse(new Dictionary<string, string> { [V.RefusalKindParameter] = "policy" }).RefusalKind);
        Assert.Null(V.Parse(new Dictionary<string, string> { [V.RefusalKindParameter] = "problems" }).RefusalKind);
    }

    [Theory]
    [InlineData("th-TH")]
    [InlineData("ar-SA")]
    [InlineData("fa-IR")]
    public void TheTimelinesWireDatesAreReadTheSameInEveryCalendar(string culture)
    {
        var data = new AdminInsightsProblemsPage
        {
            From = "2026-11-24T00:00:00Z", To = "2026-12-24T00:00:00Z", Tz = "UTC",
            Timeline = [new() { Date = "2026-12-01", FailedStarts = 2, HeavyBuffering = 3 }],
        };
        var previous = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo(culture);
            var buckets = AdminInsightsProblemsTimeline.Build(data, refused: false);
            Assert.Equal(30, buckets.Count);
            Assert.Equal(5, buckets.Sum(bucket => bucket.Total));
            Assert.Equal(5, buckets.Single(bucket => bucket.First == new DateOnly(2026, 12, 1)).Total);
        }
        finally { CultureInfo.CurrentCulture = previous; }
    }

    [Fact]
    public void EachListPagesOnItsOwnAndReturnsToTheFirstPageWhenItsScopeChanges()
    {
        var cursors = new AdminInsightsProblemsCursors();
        var view = new V();
        AdminInsightsProblemsPageRequest Ask(string shared = "30d", V? asked = null, int problems = 10) => cursors.Request(shared, asked ?? view, 10, problems, 10);

        Assert.Equal(new AdminInsightsProblemsPageRequest(new(10), new(10), new(10)), Ask());
        Assert.True(cursors.Go(L.Problems, 1, "p1"));
        Assert.True(cursors.Go(L.Problems, 2, "p2"));
        Assert.True(cursors.Go(L.Groups, 1, "g1"));
        Assert.Equal(("g1", "p2", null), (Ask().Groups.Cursor, Ask().Problems.Cursor, Ask().Refusals.Cursor));
        // A page that was not visited and has no cursor is not reachable.
        Assert.False(cursors.Go(L.Problems, 4, "p4"));
        Assert.False(cursors.Go(L.Refusals, 1));
        Assert.True(cursors.Go(L.Problems, 1));
        Assert.Equal("p1", Ask().Problems.Cursor);

        // A kind filter restarts its own list only.
        Assert.Equal((null, "g1"), (Ask(asked: view with { ProblemKind = "failed_start" }).Problems.Cursor, Ask(asked: view with { ProblemKind = "failed_start" }).Groups.Cursor));
        // So does a page size.
        Assert.True(cursors.Go(L.Problems, 1, "q1"));
        Assert.Null(Ask(asked: view with { ProblemKind = "failed_start" }, problems: 25).Problems.Cursor);
        Assert.Equal(0, cursors.Page(L.Problems));
        // The window or a shared filter restarts every list.
        Assert.True(cursors.Go(L.Refusals, 1, "r1"));
        var moved = Ask("7d");
        Assert.Equal((null, null, null), (moved.Groups.Cursor, moved.Problems.Cursor, moved.Refusals.Cursor));
        Assert.True(cursors.Go(L.Groups, 1, "g2"));
        cursors.Clear();
        Assert.Null(Ask("7d").Groups.Cursor);
    }

    private static AdminInsightsProblemsPage Page(string from, string to, string tz, params AdminInsightsProblemsDay[] days) =>
        new() { From = from, To = to, Tz = tz, Timeline = [.. days] };

    [Fact]
    public void ColumnsCoverEveryLocalDayOfTheWindow()
    {
        var data = Page("2026-03-07T05:00:00.000Z", "2026-03-10T04:00:00.000Z", "America/New_York",
            new() { Date = "2026-03-07", FailedStarts = 1, HeavyBuffering = 2, EndedBeforePicture = 3, Fault = 4, NotSupported = 5, Policy = 6 },
            new() { Date = "2026-03-09", FailedStarts = 7 }, new() { Date = "2026-04-01", FailedStarts = 100 });
        // The clocks move forward on 8 March: it is still one column of one day.
        var sessions = AdminInsightsProblemsTimeline.Build(data, refused: false);
        Assert.Equal(["2026-03-07", "2026-03-08", "2026-03-09"], sessions.Select(bucket => bucket.First.ToString("yyyy-MM-dd")));
        Assert.All(sessions, bucket => Assert.Equal(bucket.First, bucket.Last));
        Assert.Equal([[1L, 2L, 3L], [0L, 0L, 0L], [7L, 0L, 0L]], sessions.Select(bucket => bucket.Counts.ToArray()));
        Assert.Equal([4L, 5L, 6L], AdminInsightsProblemsTimeline.Build(data, refused: true)[0].Counts);
    }

    [Fact]
    public void ALongWindowGroupsDaysIntoAtMostThirtyColumns()
    {
        var data = Page("2026-01-01T00:00:00.000Z", "2026-04-01T00:00:00.000Z", "UTC",
            new() { Date = "2026-01-01", FailedStarts = 1 }, new() { Date = "2026-01-03", FailedStarts = 2 }, new() { Date = "2026-03-31", FailedStarts = 4 });
        // 90 days: three to a column.
        var buckets = AdminInsightsProblemsTimeline.Build(data, refused: false);
        Assert.Equal(30, buckets.Count);
        Assert.Equal((new DateOnly(2026, 1, 1), new DateOnly(2026, 1, 3), 3L), (buckets[0].First, buckets[0].Last, buckets[0].Total));
        Assert.Equal((new DateOnly(2026, 3, 29), new DateOnly(2026, 3, 31), 4L), (buckets[^1].First, buckets[^1].Last, buckets[^1].Total));
        // 91 days: four to a column, and the last one stops at the window's last day.
        var longer = AdminInsightsProblemsTimeline.Build(Page("2026-01-01T00:00:00.000Z", "2026-04-02T00:00:00.000Z", "UTC"), refused: false);
        Assert.Equal(23, longer.Count);
        Assert.Equal(new DateOnly(2026, 4, 1), longer[^1].Last);
    }

    [Theory]
    [InlineData(0, 4)]
    [InlineData(3, 4)]
    [InlineData(4, 4)]
    [InlineData(5, 8)]
    [InlineData(41, 44)]
    public void TheAxisTopsOutAtAMultipleOfFour(long peak, long expected) => Assert.Equal(expected,
        AdminInsightsProblemsTimeline.ScaleMax([new(default, default, [peak, 0, 0])]));

    [Fact]
    public void UpToSevenDateTicksAreSpreadOverTheColumns()
    {
        Assert.Equal([0, 1, 2], AdminInsightsProblemsTimeline.Ticks(3));
        Assert.Equal([0, 5, 10, 15, 19, 24, 29], AdminInsightsProblemsTimeline.Ticks(30));
        Assert.Equal([0], AdminInsightsProblemsTimeline.Ticks(1));
        Assert.Empty(AdminInsightsProblemsTimeline.Ticks(0));
    }

    [Fact]
    public void TheFilteredSeriesStaySolid()
    {
        Assert.Null(AdminInsightsProblemsTimeline.Highlighted(null, V.ProblemKinds));
        Assert.Equal([0, 1], AdminInsightsProblemsTimeline.Highlighted("problems", V.ProblemKinds));
        Assert.Equal([2], AdminInsightsProblemsTimeline.Highlighted("policy", V.RefusalKinds));
    }

    private static AdminInsightsProblemsPage Totals(long failed, long buffering, long ended, long fault, long unsupported) => new()
    {
        Totals = new() { FailedStarts = failed, HeavyBuffering = buffering, EndedBeforePicture = ended, RefusedStarts = new() { Fault = fault, NotSupported = unsupported } },
    };

    [Fact]
    public void ASummaryCardLeadsToWhatItCounts()
    {
        var data = Totals(1, 2, 3, 4, 5);
        Assert.Equal(new AdminInsightsProblemsJump(false, "problems"), AdminInsightsProblemsTimeline.Card(data, "problems"));
        Assert.Equal(new AdminInsightsProblemsJump(false, "failed_start"), AdminInsightsProblemsTimeline.Card(data, "failed"));
        Assert.Equal(new AdminInsightsProblemsJump(false, "heavy_buffering"), AdminInsightsProblemsTimeline.Card(data, "buffering"));
        Assert.Equal(new AdminInsightsProblemsJump(false, "ended_before_picture"), AdminInsightsProblemsTimeline.Card(data, "ended"));
        Assert.Equal(new AdminInsightsProblemsJump(true, "not_supported"), AdminInsightsProblemsTimeline.Card(data, "unsupported"));
        // With no such session, the two cards that count refusals lead to the server's faults.
        var refusedOnly = Totals(0, 0, 0, 4, 0);
        Assert.Equal(new AdminInsightsProblemsJump(true, "fault"), AdminInsightsProblemsTimeline.Card(refusedOnly, "problems"));
        Assert.Equal(new AdminInsightsProblemsJump(true, "fault"), AdminInsightsProblemsTimeline.Card(refusedOnly, "failed"));
        Assert.Null(AdminInsightsProblemsTimeline.Card(refusedOnly, "buffering"));
        Assert.Null(AdminInsightsProblemsTimeline.Card(refusedOnly, "unsupported"));
        Assert.Null(AdminInsightsProblemsTimeline.Card(Totals(0, 0, 0, 0, 0), "problems"));
    }

    [Fact]
    public void TheViewIsRememberedPerServerAndAccount()
    {
        var directory = Path.Combine(Path.GetTempPath(), "silo-insights-problems-" + Guid.NewGuid().ToString("N"));
        try
        {
            var query = new Dictionary<string, string>
            {
                ["tab"] = "problems", ["view"] = "x", ["range"] = "7d", ["client_name"] = "Silo & Web=1", ["problem_kind"] = "problems",
            };
            var filters = AdminInsightsProblemsPreferences.FiltersOnly(query);
            Assert.Equal("range=7d&client_name=Silo%20%26%20Web%3D1&problem_kind=problems", filters);
            var saved = new AdminInsightsProblemsSaved(filters, 25, 50, 100);
            new AdminInsightsProblemsPreferences(directory).Write("https://one.invalid/", "7", saved);

            var reopened = new AdminInsightsProblemsPreferences(directory);
            Assert.Equal(saved, reopened.Read("https://one.invalid", "7"));
            Assert.Equal("Silo & Web=1", AdminInsightsProblemsPreferences.Parse(reopened.Read("https://one.invalid", "7").Filters)["client_name"]);
            Assert.True(reopened.Read("https://one.invalid", "8").IsDefault);
            Assert.True(reopened.Read("https://two.invalid", "7").IsDefault);
            var file = Assert.Single(Directory.GetFiles(directory));
            Assert.DoesNotContain("invalid", Path.GetFileName(file));

            reopened.Write("https://one.invalid", "7", new AdminInsightsProblemsSaved());
            Assert.Empty(Directory.GetFiles(directory));
        }
        finally { if (Directory.Exists(directory)) Directory.Delete(directory, true); }
    }

    [Fact]
    public void MaximumUnicodeNamesRoundTripAndAnOversizedWriteKeepsTheReadableFile()
    {
        var directory = Path.Combine(Path.GetTempPath(), "silo-insights-problems-" + Guid.NewGuid().ToString("N"));
        try
        {
            var name = new string('界', 1024);
            var filters = AdminInsightsProblemsPreferences.FiltersOnly(new Dictionary<string, string>
            {
                [V.ClientParameter] = name, [V.PlatformParameter] = name, [V.DeviceParameter] = name,
            });
            var saved = new AdminInsightsProblemsSaved(filters, 25, 50, 100);
            var store = new AdminInsightsProblemsPreferences(directory);
            store.Write("https://one.invalid", "7", saved);
            Assert.Equal(saved, new AdminInsightsProblemsPreferences(directory).Read("https://one.invalid", "7"));
            store.Write("https://one.invalid", "7", new("client_name=" + new string('x', 65536)));
            Assert.Equal(saved, new AdminInsightsProblemsPreferences(directory).Read("https://one.invalid", "7"));
        }
        finally { if (Directory.Exists(directory)) Directory.Delete(directory, true); }
    }

    [Fact]
    public void AnUnreadableOrUnknownStoreFallsBackToTheDefaults()
    {
        var directory = Path.Combine(Path.GetTempPath(), "silo-insights-problems-" + Guid.NewGuid().ToString("N"));
        try
        {
            new AdminInsightsProblemsPreferences(directory).Write("https://one.invalid", "7", new("range=7d"));
            var file = Assert.Single(Directory.GetFiles(directory));
            File.WriteAllText(file, "not json");
            Assert.True(new AdminInsightsProblemsPreferences(directory).Read("https://one.invalid", "7").IsDefault);
            File.WriteAllText(file, """{"filters":"\uD800","groups":25}""");
            Assert.True(new AdminInsightsProblemsPreferences(directory).Read("https://one.invalid", "7").IsDefault);
            // A size the menu does not offer and a parameter the tab does not own are dropped.
            File.WriteAllText(file, """{"filters":"range=7d&session=1","groups":7,"problems":"50","refusals":50}""");
            Assert.Equal(new AdminInsightsProblemsSaved("range=7d", 10, 10, 50), new AdminInsightsProblemsPreferences(directory).Read("https://one.invalid", "7"));
        }
        finally { if (Directory.Exists(directory)) Directory.Delete(directory, true); }
    }

    [Fact]
    public void WithoutADirectoryTheViewLastsForTheSession()
    {
        var store = new AdminInsightsProblemsPreferences();
        store.Write("https://one.invalid", "7", new(Groups: 50));
        Assert.Equal(50, store.Read("https://one.invalid", "7").Groups);
    }

    [Fact]
    public void ThePagedResponseReadsItsPagesAndDays()
    {
        var page = JsonSerializer.Deserialize<AdminInsightsProblemsPage>(AdminInsightsWire.ProblemsPage)!;
        Assert.Equal((2L, 0L), (page.ProblemsTotal, page.ProblemsBefore));
        Assert.Equal("problems-next", page.ProblemsPage.NextCursor);
        Assert.Equal(("1.3.0", "31"), (page.Problems[0].ClientVersion, page.Problems[0].ClientBuild));
        Assert.Equal(14, AdminInsightsProblemsTimeline.Build(page, refused: true).Sum(bucket => bucket.Total));
        Assert.Equal(2, AdminInsightsProblemsTimeline.Build(page, refused: false).Sum(bucket => bucket.Total));
    }

    [Fact]
    public void AClientVersionRowNamesItsBuild()
    {
        var data = new AdminInsightsDevices
        {
            ClientVersions = [new() { ClientName = "Silo for Android TV", ClientVersion = "1.3.0", ClientBuild = "31" }, new() { ClientName = "Silo Web", ClientVersion = "2.0" }],
        };
        Assert.Equal(["1.3.0 (31)", "2.0"], AdminInsightsDevicesPresentation.Versions(data).Select(row => row.Version));
    }
}
