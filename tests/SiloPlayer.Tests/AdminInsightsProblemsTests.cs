using System.Globalization;
using System.Net;
using System.Text.Json.Nodes;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Admin;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Admin;
using P = SiloPlayer.Core.Services.Admin.AdminInsightsProblemsPresentation;
using V = SiloPlayer.Core.Services.Admin.AdminInsightsProblemsView;

namespace SiloPlayer.Tests;

/// <summary>
/// Admin Insights › Problems (official e0fef3293, #6210): the request, the answer, the location it keeps its grouping and filters in,
/// and the wording of its cards and rows. The response fixture is the official contract's.
/// </summary>
public sealed class AdminInsightsProblemsTests : IDisposable
{
    private const string Base = "/api/v2/admin/insights";
    private readonly CultureInfo _previous = CultureInfo.CurrentCulture;

    public AdminInsightsProblemsTests() => CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("en-US");

    public void Dispose() => CultureInfo.CurrentCulture = _previous;

    private static (AdminMonitorKit Kit, AdminMonitorAuthority Authority, AdminInsightsApi Api) Create()
    {
        var kit = AdminMonitorKit.Create();
        return (kit, new AdminMonitorAuthority(kit.Client, kit.Auth), new AdminInsightsApi(kit.Client));
    }

    private static AdminInsightsProblems Data() =>
        System.Text.Json.JsonSerializer.Deserialize<AdminInsightsProblems>(AdminInsightsWire.Problems)!;

    private static Dictionary<string, string> Query(params (string, string)[] values) =>
        values.ToDictionary(value => value.Item1, value => value.Item2, StringComparer.Ordinal);

    // ── Request ──────────────────────────────────────────────

    [Fact]
    public void ThePathSendsTheWindowTheGroupingAndOnlyTheFiltersThatAreSet()
    {
        Assert.Equal(Base + "/problems?range=30d&tz=UTC&group_by=client", AdminInsightsApi.ProblemsPath(new()));
        var window = new AdminInsightsWindow { Range = AdminInsightsRange.Days7, Tz = "America/New_York", LibraryId = "4", UserId = "12" };
        var view = new V("adaptation_reason", "Silo Web", "web", "Pixel 9", "transcode", "bandwidth_limit");
        Assert.Equal(Base + "/problems?range=7d&tz=America%2FNew_York&library_id=4&user_id=12&group_by=adaptation_reason&client_name=Silo%20Web" +
            "&device_platform=web&device_model=Pixel%209&play_method=transcode&adaptation_reason=bandwidth_limit&refresh=true",
            AdminInsightsApi.ProblemsPath(window, view, refresh: true));
    }

    [Fact]
    public async Task TheReadParsesTheOfficialAnswer()
    {
        var (kit, authority, api) = Create();
        using var _k = kit; using var _a = authority;
        kit.Http.Respond = (_, _) => Task.FromResult(AdminMonitorKit.Json(AdminInsightsWire.Problems));
        using var lease = authority.Capture();
        var data = await api.GetProblemsAsync(lease, new AdminInsightsWindow(), new V("device"));
        Assert.Equal(["GET " + Base + "/problems?range=30d&tz=UTC&group_by=device"], kit.Http.Requests.ToArray());
        Assert.Equal((37L, 12L, 5L, 14L, 18L), (data.Totals.Problems, data.Totals.FailedStarts, data.Totals.RefusedStarts.Fault,
            data.Totals.RefusedStarts.NotSupported, data.Totals.RefusedStarts.Policy));
        Assert.Equal(2, data.Problems.Count);
        Assert.Null(data.Problems[1].SeasonNumber);
        Assert.Equal("decode_error", data.Problems[1].FailureClassification);
    }

    [Fact]
    public async Task AServerWithoutTheRouteOrWithAnUnusableAnswerFailsTheRead()
    {
        var (kit, authority, api) = Create();
        using var _k = kit; using var _a = authority;
        using var lease = authority.Capture();
        kit.Http.Respond = (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        await Assert.ThrowsAsync<AdminInsightsUnsupportedException>(() => api.GetProblemsAsync(lease, new AdminInsightsWindow()));
        var broken = JsonNode.Parse(AdminInsightsWire.Problems)!.AsObject();
        broken["problems"] = null;
        var body = broken.ToJsonString();
        kit.Http.Respond = (_, _) => Task.FromResult(AdminMonitorKit.Json(body));
        await Assert.ThrowsAsync<InvalidDataException>(() => api.GetProblemsAsync(lease, new AdminInsightsWindow()));
    }

    [Fact]
    public async Task TheProblemsCapabilityIsOptionalSoAnOlderServersCapabilitiesStillParse()
    {
        var (kit, authority, api) = Create();
        using var _k = kit; using var _a = authority;
        string body = AdminInsightsWire.Capabilities;
        kit.Http.Respond = (_, _) => Task.FromResult(AdminMonitorKit.Json(body));
        using var lease = authority.Capture();
        Assert.True((await api.GetCapabilitiesAsync(lease))!.Problems);
        var older = JsonNode.Parse(AdminInsightsWire.Capabilities)!.AsObject();
        Assert.True(older.Remove("problems"));
        body = older.ToJsonString();
        Assert.False((await api.GetCapabilitiesAsync(lease))!.Problems);
    }

    // ── Tabs and location ────────────────────────────────────

    [Fact]
    public void TheTabIsOfferedAndShownOnlyWhereTheServerReportsIt()
    {
        Assert.Equal(["activity", "playback", "problems", "titles", "library", "people", "devices", "bandwidth", "ai"],
            AdminInsightsTabs.Shown(problems: true).Select(tab => tab.Wire()));
        Assert.Equal(["activity", "playback", "titles", "library", "people", "devices", "bandwidth", "ai"],
            AdminInsightsTabs.Shown(problems: false).Select(tab => tab.Wire()));
        Assert.Equal(AdminInsightsTab.Activity, AdminInsightsTabs.Effective(AdminInsightsTab.Problems, problems: false));
        Assert.Equal(AdminInsightsTab.Problems, AdminInsightsTabs.Effective(AdminInsightsTab.Problems, problems: true));
        Assert.Equal(AdminInsightsTab.Titles, AdminInsightsTabs.Effective(AdminInsightsTab.Titles, problems: false));
        Assert.True(AdminInsightsTabs.TryParse("problems", out var parsed) && parsed == AdminInsightsTab.Problems);
        Assert.True(AdminInsightsTab.Problems.ShowsAccountFilter());
    }

    [Fact]
    public void TheLocationKeepsTheGroupingAndFiltersAndIgnoresWhatItDoesNotKnow()
    {
        Assert.Equal(new V(), V.Parse(null));
        Assert.Equal(new V("device", "Silo Web", "web", "Pixel 9", "remux", "buffering"), V.Parse(Query(("group_by", "device"),
            ("client_name", " Silo Web "), ("device_platform", "web"), ("device_model", "Pixel 9"), ("play_method", "remux"), ("adaptation_reason", "buffering"))));
        Assert.Equal(new V(), V.Parse(Query(("group_by", "user"), ("client_name", "  "), ("play_method", "direct_stream"), ("adaptation_reason", "new_reason"),
            ("device_model", new string('x', 1025)))));

        var start = new AdminRouteRequest(AdminRoute.Insights, Query(("tab", "problems"), ("group_by", "device"), ("range", "7d")));
        Assert.Equal("/admin/insights?range=7d&tab=problems", V.With(start, V.GroupByParameter, "client").Href);
        Assert.Equal("/admin/insights?group_by=platform&range=7d&tab=problems", V.With(start, V.GroupByParameter, "platform").Href);
        var filtered = V.With(start, V.ClientParameter, "Silo Web");
        Assert.Equal("Silo Web", V.Parse(filtered.Query).ClientName);
        Assert.Equal(start.Href, V.With(filtered, V.ClientParameter, null).Href);
    }

    [Fact]
    public void EveryConversionReasonHasALabel()
    {
        Assert.Equal(17, V.ReasonCodes.Count);
        Assert.All(V.ReasonCodes, code => Assert.NotEqual(code, P.ReasonLabel(code)));
        Assert.Equal("Connection too slow", P.ReasonLabel("bandwidth_limit"));
        Assert.Equal("new_reason", P.ReasonLabel("new_reason"));
    }

    [Fact]
    public void GroupRowsAreNamedAndFilterByWhatTheServerAccepts()
    {
        Assert.Equal(["Client", "Platform", "Device", "Play method", "Conversion reason"], V.GroupByValues.Select(P.GroupByLabel));
        Assert.Equal("Silo Web", P.GroupLabel("client", "Silo Web"));
        Assert.Equal("Unknown", P.GroupLabel("client", ""));
        Assert.Equal("Unknown", P.GroupLabel("device", "Unknown"));
        Assert.Equal("Direct Play", P.GroupLabel("play_method", "direct"));
        Assert.Equal("Unknown", P.GroupLabel("play_method", "unknown"));
        Assert.Equal("No conversion", P.GroupLabel("adaptation_reason", "none"));
        Assert.Equal("Unknown", P.GroupLabel("adaptation_reason", "unknown"));
        Assert.Equal("Video codec not supported", P.GroupLabel("adaptation_reason", "video_codec_unsupported"));
        Assert.Equal("new_reason", P.GroupLabel("adaptation_reason", "new_reason"));

        Assert.Equal(new("client_name", "Silo Web"), P.GroupFilter("client", "Silo Web"));
        Assert.Equal(new("device_platform", "Unknown"), P.GroupFilter("platform", "Unknown"));
        Assert.Equal(new("device_model", "Pixel 9"), P.GroupFilter("device", "Pixel 9"));
        Assert.Equal(new("play_method", "remux"), P.GroupFilter("play_method", "remux"));
        Assert.Equal(new("adaptation_reason", "buffering"), P.GroupFilter("adaptation_reason", "buffering"));
        Assert.Null(P.GroupFilter("play_method", "unknown"));
        Assert.Null(P.GroupFilter("adaptation_reason", "none"));
        Assert.Null(P.GroupFilter("adaptation_reason", "unknown"));
        Assert.Null(P.GroupFilter("client", ""));
    }

    [Fact]
    public void ChipsNameTheClientPlatformAndDeviceFiltersAndHowToRemoveThem()
    {
        Assert.Empty(P.Chips(new V("client", PlayMethod: "direct", AdaptationReason: "buffering")));
        Assert.Equal(
            [("client_name", "Client: Silo Web", "Remove Client: Silo Web filter"), ("device_platform", "Platform: Unknown", "Remove Platform: Unknown filter"),
             ("device_model", "Device: Pixel 9", "Remove Device: Pixel 9 filter")],
            P.Chips(new V("client", "Silo Web", "Unknown", "Pixel 9")).Select(chip => (chip.Parameter, chip.Label, chip.RemoveLabel)));
    }

    // ── Cards and notes ──────────────────────────────────────

    [Fact]
    public void CardsAndNotesCountWhatTheAnswerSays()
    {
        var data = Data();
        Assert.Equal(["32 in 1,240 sessions", "5 refused starts"], P.ProblemsCardLines(data));
        Assert.Equal(17, P.FailedStartsValue(data));
        Assert.Equal(["12 in sessions", "5 refused by server"], P.FailedStartsCardLines(data));
        Assert.Equal("3 web sessions unverified", P.WebUnverified(data.Coverage));
        data.Coverage.ReportsSince = "2025-12-13T12:00:00Z";
        Assert.Equal(
        [
            "Picture reported in 1,060 of 1,240 sessions. 138 sessions sent no reports. Reports since Dec 13, 2025.",
            "Refused by policy: 18. Not counted as problems.",
        ], P.Notes(data));
        data.From = "2025-09-01T00:00:00Z";
        Assert.Equal("Refused starts are kept for 90 days.", P.Notes(data)[^1]);
        data.Coverage.ReportsSince = null;
        data.Totals.RefusedStarts.Policy = 0;
        Assert.Equal(["Refused starts are kept for 90 days."], P.Notes(data));
    }

    [Fact]
    public void CountsOfOneAndTwoReadInTheirOwnForms()
    {
        var data = Data();
        data.Coverage.Sessions = 1;
        data.Coverage.PicturedSessions = 1;
        data.Coverage.UnreportedSessions = 1;
        data.Coverage.ReportsSince = "2025-12-13T12:00:00Z";
        data.Coverage.UnverifiedWebSessions = 1;
        data.Totals.FailedStarts = 1;
        data.Totals.HeavyBuffering = 0;
        data.Totals.RefusedStarts.Fault = 1;
        Assert.Equal(["1 in 1 session", "1 refused start"], P.ProblemsCardLines(data));
        Assert.Equal("1 web session unverified", P.WebUnverified(data.Coverage));
        Assert.Equal("Picture reported in 1 of 1 session. 1 session sent no reports. Reports since Dec 13, 2025.", P.Notes(data)[0]);
        data.Totals.RefusedStarts.Fault = 2;
        Assert.Equal("2 refused starts", P.ProblemsCardLines(data)[1]);
        data.Coverage.UnverifiedWebSessions = 0;
        Assert.Null(P.WebUnverified(data.Coverage));

        Assert.Equal("Showing the newest 1 row. Narrow the range or filters to see more.", P.Truncated(groups: false, 1));
        Assert.Equal("Showing the newest 100 rows. Narrow the range or filters to see more.", P.Truncated(groups: false, 100));
        Assert.Equal("Showing the 1 group with the most sessions. Narrow the range or filters to see more.", P.Truncated(groups: true, 1));
        Assert.Equal("Showing the 2 groups with the most sessions. Narrow the range or filters to see more.", P.Truncated(groups: true, 2));
        Assert.Equal("Showing the 200 groups with the most sessions. Narrow the range or filters to see more.", P.Truncated(groups: true, 200));
    }

    [Fact]
    public void AnEmptyListSaysWhetherThereWereSessionsOrReports()
    {
        Assert.Equal("No sessions in this range.", P.EmptyText(new()));
        Assert.Equal("No playback reports are available for these sessions. Reports start with this update, and some apps, such as Jellyfin players, never send them.",
            P.EmptyText(new() { Sessions = 4 }));
        Assert.Equal("No problems in this range.", P.EmptyText(new() { Sessions = 4, ReportingSessions = 1 }));
        Assert.Equal("(2 unverified)", P.Unverified(new() { UnverifiedWebSessions = 2 }));
        Assert.Null(P.Unverified(new()));
    }

    // ── Rows ─────────────────────────────────────────────────

    [Fact]
    public void EachKindOfProblemSaysWhatTheSessionRecorded()
    {
        var data = Data();
        Assert.Equal("52s stalled in 6m 50s (11%)", P.Evidence(data.Problems[0]));
        Assert.Equal("Player error: decode_error", P.Evidence(data.Problems[1]));
        Assert.Equal("Server ended the session", P.Evidence(new() { Kind = "failed_start", EndReason = "aborted" }));
        Assert.Equal("Server ended the session", P.Evidence(new() { Kind = "failed_start", EndReason = "aborted", FailureClassification = "" }));
        Assert.Equal("Player error: Unknown", P.Evidence(new() { Kind = "failed_start", EndReason = "stopped" }));
        Assert.Equal("Player error: network", P.Evidence(new() { Kind = "failed_start", EndReason = "aborted", FailureClassification = "network" }));
        Assert.Equal("0s stalled in 0s (0%)", P.Evidence(new() { Kind = "heavy_buffering" }));
        Assert.Equal("Stopped 1m 5s after start with no picture",
            P.Evidence(new() { Kind = "ended_before_picture", StartedAt = "2026-01-02T00:00:00Z", EndedAt = "2026-01-02T00:01:04.600Z" }));
        Assert.Equal("Stopped 0s after start with no picture",
            P.Evidence(new() { Kind = "ended_before_picture", StartedAt = "2026-01-02T00:00:00Z", EndedAt = "2026-01-02T00:00:00.400Z" }));
        Assert.Equal("", P.Evidence(new() { Kind = "new_kind" }));
        Assert.Equal(["Failed start", "Heavy buffering", "Ended before picture"],
            new[] { "failed_start", "heavy_buffering", "ended_before_picture" }.Select(P.KindLabel));
        Assert.Equal(["Fault", "Not supported", "Policy"], new[] { "fault", "not_supported", "policy" }.Select(P.RefusalKindLabel));
    }

    [Fact]
    public void RefusalReasonsKeepAnUnknownCodeVisible()
    {
        Assert.Equal("HLS not supported by client", P.RefusalReasonLabel("client_hls_unsupported"));
        Assert.Equal("Server error", P.RefusalReasonLabel("internal_error"));
        Assert.Equal("Playback unavailable (brand_new_code)", P.RefusalReasonLabel("brand_new_code"));
        Assert.Equal("That subtitle track can't be used (subtitle_artifact_unavailable)", P.RefusalReasonLabel("subtitle_artifact_unavailable"));
    }

    [Fact]
    public void RowsLeadWithTheSeriesAndDropWhatAddsNothing()
    {
        Assert.Equal(("Severance", "S01E02 · Good News About Hell"), P.RowTitle("Good News About Hell", "Severance", 1, 2, "ep-1"));
        Assert.Equal(("Severance", ""), P.RowTitle("Severance", "Severance", null, null, "ep-1"));
        Assert.Equal(("Dune", ""), P.RowTitle("Dune", "", null, null, "movie-1"));
        Assert.Equal(("movie-1", ""), P.RowTitle("", null, null, null, "movie-1"));
        Assert.Equal(("—", ""), P.RowTitle("", null, null, null, ""));
        Assert.Equal("Alex", P.ProfileLine("alex", "Alex"));
        Assert.Equal("", P.ProfileLine("alex", "alex"));
        Assert.Equal("", P.ProfileLine("alex", ""));
        Assert.Equal("", P.DeviceLine("Unknown"));
        Assert.Equal("Pixel 9", P.DeviceLine("Pixel 9"));
        Assert.Equal("Unknown", P.DisplayName("Unknown"));
        Assert.Equal("—", P.Method(""));
        Assert.Equal("Transcode", P.Method("transcode"));
    }
}
