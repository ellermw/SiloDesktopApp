using System.Globalization;
using System.Net;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Admin;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Admin;
using P = SiloPlayer.Core.Services.Admin.AdminLiveInsightsPresentation;
using T = SiloPlayer.Core.Services.Admin.AdminLiveInsightsText;

namespace SiloPlayer.Tests;

/// <summary>
/// Insights › Live (official 8050e7785, #7062; <c>LiveTvTab.test.tsx</c> and <c>liveTvText.test.ts</c>): the gate, the two reads and their
/// window, the labels, the rows and the paged session list.
/// </summary>
public sealed class AdminLiveInsightsTests
{
    private sealed class CultureScope : IDisposable
    {
        private readonly CultureInfo _previous = CultureInfo.CurrentCulture;
        public CultureScope() => CultureInfo.CurrentCulture = new CultureInfo("en-US");
        public void Dispose() => CultureInfo.CurrentCulture = _previous;
    }

    private const string Summary = """
        {"from":"2026-03-08T05:00:00Z","to":"2026-03-10T04:00:00Z","sessions":1234,"failed":1,"watched_seconds":600.5,"viewers":2,
        "top_channels":[{"channel_id":"c1","channel_name":"News One","channel_number":"101","sessions":1,"watched_seconds":600},
        {"channel_id":"c2","channel_name":"","channel_number":"","sessions":3,"watched_seconds":15}],
        "play_methods":[{"code":"copy","count":1}],
        "transcode_reasons":[{"code":"audio_channels","count":3},{"code":"audio_channels","value":"unknown","count":2}],
        "failures":[{"code":"upstream_lost","count":1}]}
        """;

    private static string Entry(string id, string extra = "") =>
        "{\"session_id\":\"" + id + "\",\"user_id\":\"7\",\"profile_id\":\"default\",\"profile_name\":\"Den\",\"channel_id\":\"c1\",\"channel_name\":\"News One\"," +
        "\"channel_number\":\"101\",\"programs\":[],\"started_at\":\"2026-03-08T12:00:00.000Z\",\"ended_at\":\"2026-03-08T12:00:15.000Z\",\"watched_seconds\":15," +
        "\"outcome\":\"failed\",\"end_reason\":\"upstream_lost\",\"play_method\":\"copy\",\"reasons\":[],\"source\":{\"interlaced\":false},\"epochs\":0,\"redials\":0" + extra + "}";

    private static string History(string? next, params string[] entries) =>
        "{\"items\":[" + string.Join(",", entries) + "],\"page\":{\"has_more\":" + (next != null ? "true,\"next_cursor\":\"" + next + "\"" : "false") + "}}";

    // ── Tab ──────────────────────────────────────────────────

    [Fact]
    public void TheTabIsLastAndOfferedOnlyWhereTheServerHasTvAdministration()
    {
        Assert.Equal(AdminInsightsTab.LiveTv, AdminInsightsTabs.Ordered[^1]);
        Assert.Equal("livetv", AdminInsightsTab.LiveTv.Wire());
        Assert.True(AdminInsightsTabs.TryParse("livetv", out var parsed) && parsed == AdminInsightsTab.LiveTv);
        Assert.DoesNotContain(AdminInsightsTab.LiveTv, AdminInsightsTabs.Shown(problems: true, downloads: true));
        Assert.Equal(AdminInsightsTab.LiveTv, AdminInsightsTabs.Shown(problems: false, liveTv: true)[^1]);
        Assert.Equal(AdminInsightsTab.Activity, AdminInsightsTabs.Effective(AdminInsightsTab.LiveTv, problems: true, downloads: true));
        Assert.Equal(AdminInsightsTab.LiveTv, AdminInsightsTabs.Effective(AdminInsightsTab.LiveTv, problems: false, liveTv: true));
        var tab = AdminInsightsTab.LiveTv;
        Assert.True(tab.ShowsToolbar());
        Assert.True(tab.ShowsAccountFilter());
        Assert.True(tab.ShowsTimezoneFilter());
        Assert.False(tab.ShowsLibraryFilter());
        Assert.Equal("Live", AdminInsightsText.T(tab.LabelKey()));
    }

    // ── Reads ────────────────────────────────────────────────

    [Fact]
    public void TheReadsSendThePagesWindowAndNothingElse()
    {
        var window = new AdminInsightsWindow { Tz = "America/New_York", LibraryId = "3" };
        Assert.Equal("/api/v2/admin/tv/live/insights?range=30d&tz=America%2FNew_York", AdminLiveInsightsApi.SummaryPath(window));
        Assert.Equal("/api/v2/admin/tv/live/history?range=30d&tz=America%2FNew_York&limit=25", AdminLiveInsightsApi.HistoryPath(window));
        // Custom dates chosen the wrong way round are read between the two days, and only a custom range sends them.
        var custom = window with { Range = AdminInsightsRange.Custom, FromDate = "2026-03-09", ToDate = "2026-03-08", UserId = "7", ProfileId = "p" };
        Assert.Equal("/api/v2/admin/tv/live/history?range=custom&tz=America%2FNew_York&from_date=2026-03-08&to_date=2026-03-09&user_id=7&limit=25&cursor=a%2Fb%3D",
            AdminLiveInsightsApi.HistoryPath(custom, "a/b="));
        Assert.DoesNotContain("from_date", AdminLiveInsightsApi.SummaryPath(custom with { Range = AdminInsightsRange.All }));
    }

    [Fact]
    public async Task TheReadsDecodeTheOfficialShapesAndKeepARefusedReadsStatus()
    {
        using var kit = AdminMonitorKit.Create();
        using var authority = new AdminMonitorAuthority(kit.Client, kit.Auth);
        var api = new AdminLiveInsightsApi(kit.Client);
        kit.Http.Respond = (request, _) => Task.FromResult(request.RequestUri!.AbsolutePath.EndsWith("/insights", StringComparison.Ordinal)
            ? AdminMonitorKit.Json(Summary)
            : request.RequestUri.Query.Contains("cursor=next", StringComparison.Ordinal)
                ? new HttpResponseMessage(HttpStatusCode.NotImplemented)
                : AdminMonitorKit.Json(History("next", Entry("s1"))));
        using var lease = authority.Capture();
        var window = new AdminInsightsWindow();

        var totals = await api.GetSummaryAsync(lease, window);
        Assert.Equal((1234L, 1L, 600.5, 2L, 2), (totals.Sessions, totals.Failed, totals.WatchedSeconds, totals.Viewers, totals.TopChannels.Count));
        var page = await api.GetHistoryAsync(lease, window);
        var entry = Assert.Single(page.Items);
        Assert.Equal(("s1", (string?)null, (string?)null, "copy"), (entry.SessionId, entry.ClientName, entry.Refusal, entry.PlayMethod));
        Assert.True(page.Page is { HasMore: true, NextCursor: "next" });
        var refused = await Assert.ThrowsAsync<ApiException>(() => api.GetHistoryAsync(lease, window, "next"));
        Assert.Equal(501, refused.StatusCode);
        Assert.Equal(["GET " + AdminLiveInsightsApi.SummaryPath(window), "GET " + AdminLiveInsightsApi.HistoryPath(window),
            "GET " + AdminLiveInsightsApi.HistoryPath(window, "next")], kit.Http.Requests.ToArray());
    }

    [Theory]
    [InlineData("""{"sessions":1}""")]
    [InlineData("""{"sessions":1,"failed":0,"watched_seconds":1,"viewers":1,"top_channels":null,"play_methods":[],"transcode_reasons":[],"failures":[]}""")]
    [InlineData("""{"sessions":1,"failed":0,"watched_seconds":1,"viewers":1,"top_channels":[],"play_methods":[null],"transcode_reasons":[],"failures":[]}""")]
    [InlineData("""{"sessions":1,"failed":1,"watched_seconds":0,"viewers":1,"top_channels":[],"play_methods":[],"transcode_reasons":[],"failures":[{"code":null,"count":1}]}""")]
    [InlineData("""{"sessions":1,"failed":0,"watched_seconds":1,"viewers":1,"top_channels":[],"play_methods":[],"transcode_reasons":[{"code":null,"count":1}],"failures":[]}""")]
    public async Task AnUnusableAnswerIsAnError(string body)
    {
        using var kit = AdminMonitorKit.Create();
        using var authority = new AdminMonitorAuthority(kit.Client, kit.Auth);
        var api = new AdminLiveInsightsApi(kit.Client);
        kit.Http.Respond = (_, _) => Task.FromResult(AdminMonitorKit.Json(body));
        using var lease = authority.Capture();
        await Assert.ThrowsAsync<InvalidDataException>(() => api.GetSummaryAsync(lease, new AdminInsightsWindow()));
    }

    [Theory]
    [InlineData("\"session_id\":\"s1\"", "\"session_id\":null")]
    [InlineData("\"session_id\":\"s1\"", "\"session_id\":\" \"")]
    [InlineData("\"end_reason\":\"upstream_lost\"", "\"end_reason\":null")]
    [InlineData("\"reasons\":[]", "\"reasons\":[{\"code\":null}]")]
    [InlineData("\"programs\":[]", "\"programs\":[{\"title\":null}]")]
    public async Task UnusableHistoryMembersFailOnlyTheList(string original, string replacement)
    {
        using var kit = AdminMonitorKit.Create();
        using var authority = new AdminMonitorAuthority(kit.Client, kit.Auth);
        var api = new AdminLiveInsightsApi(kit.Client);
        var body = History(null, Entry("s1").Replace(original, replacement, StringComparison.Ordinal));
        kit.Http.Respond = (_, _) => Task.FromResult(AdminMonitorKit.Json(body));
        using var lease = authority.Capture();
        var report = await AdminLiveInsightsReport.ReadAsync(_ => Task.FromResult(new AdminLiveInsights { Sessions = 1 }),
            (cursor, ct) => api.GetHistoryAsync(lease, new AdminInsightsWindow(), cursor, ct));
        Assert.IsType<InvalidDataException>(report.HistoryError);
        Assert.Equal((1L, 0), (report.Totals.Sessions, report.PageCount));
        Assert.Empty(report.Rows);
    }

    // ── Words (liveTvText.test.ts, LiveTvTab.test.tsx) ───────

    [Fact]
    public void FailuresAndReasonsHaveTheOfficialLabels()
    {
        Assert.Equal("Source sent a repeating placeholder clip", T.FailureText("repeating_clip"));
        Assert.Equal("Stopped by an administrator", T.FailureText("stopped_by_admin"));
        Assert.Equal("Denied by server policy", T.FailureText("policy_denied"));
        Assert.Equal("Server couldn’t transcode fast enough", T.FailureText("conversion_too_slow"));
        Assert.Equal("Server cannot transcode 4K (HEVC players can still direct play)", T.FailureText("too_large_to_convert"));
        Assert.Equal("a_later_code", T.FailureText("a_later_code"));
        Assert.Equal("Client didn’t report HEVC, or channel exceeds its limits", T.ReasonLabel("hevc_not_given"));
        Assert.Equal("HDR channel, client didn’t report HDR", T.ReasonLabel("hevc_not_given", "not_hdr"));
        Assert.Equal("More than 2 audio channels", T.ReasonLabel("audio_channels"));
        Assert.Equal("Unknown audio channel count", T.ReasonLabel("audio_channels", "unknown"));
        Assert.Equal("Non-LC AAC profile", T.ReasonLabel("audio_profile"));
        Assert.Equal("Unknown AAC profile", T.ReasonLabel("audio_profile", "unknown"));
        Assert.Equal("Possible HE-AAC audio", T.ReasonLabel("audio_profile", "may_be_he"));
        Assert.Equal("Non-AAC or incompatible AAC audio", T.ReasonLabel("audio_codec"));
        Assert.Equal("later=1", T.ReasonLabel("later", "1"));
    }

    [Theory]
    [InlineData("hevc_not_given", "not_declared", "The channel is HEVC, and this player didn’t say it can play HEVC")]
    [InlineData("hdr", "hlg", "The video is HDR (HLG), so its colors are converted to SDR")]
    [InlineData("video_codec_not_h264", "mpeg2video", "The video is MPEG-2, not H.264")]
    [InlineData("bit_depth", "10", "The video is 10-bit, not 8-bit")]
    [InlineData("chroma", "unknown", "The stream doesn’t say the video’s color format")]
    [InlineData("too_large", "2560x1440", "The picture (2560x1440) is larger than 1080p")]
    [InlineData("copy_unsafe", "parameter_sets", "Passing this stream through failed in the last hour: its video settings keep changing")]
    [InlineData("audio_codec", "ac3", "The audio is AC-3, which not every player plays")]
    [InlineData("audio_profile", "he_v2", "The audio is AAC HE v2, not AAC-LC")]
    [InlineData("audio_channels", "6", "The audio has 6 channels; players get stereo")]
    [InlineData("later", null, "Another reason (later)")]
    public void ASessionsReasonsReadAsSentences(string code, string? value, string expected) => Assert.Equal(expected, T.ReasonText(code, value));

    [Fact]
    public void TotalsChannelsAndRowsReadAsTheOfficialTabWritesThem()
    {
        using var _ = new CultureScope();
        var data = System.Text.Json.JsonSerializer.Deserialize<AdminLiveInsights>(Summary)!;
        var kpis = P.Kpis(data);
        Assert.Equal(["Live sessions", "Watch time", "Active accounts", "Failed sessions"], kpis.Select(kpi => kpi.Label));
        Assert.Equal("1,234", kpis[0].Value);
        Assert.Equal(ActivityTone.Warning, kpis[3].Accent);
        data.Failed = 0;
        Assert.Null(P.Kpis(data)[3].Accent);

        var channels = P.TopChannels(data);
        Assert.Equal(("101 News One", "1 session"), (channels[0].Label, channels[0].Secondary));
        Assert.Equal(("Deleted channel", "3 sessions"), (channels[1].Label, channels[1].Secondary));
        Assert.Equal("Direct Play", Assert.Single(P.PlayMethods(data)).Label);
        Assert.Equal(["audio_channels", "audio_channels=unknown"], P.Reasons(data).Select(row => row.Id));
        Assert.Equal("Source disconnected", Assert.Single(P.Failures(data)).Label);

        var page = System.Text.Json.JsonSerializer.Deserialize<AdminLiveHistoryPage>(History(null, Entry("s1")))!;
        var played = Assert.Single(P.Rows(page.Items, value => value.UtcDateTime.ToString("HH:mm", CultureInfo.InvariantCulture)));
        Assert.Equal(("12:00", "101 News One", "NO", "No guide data", "Den", (string?)null, "15s", "Direct Play", true, "Source disconnected"),
            (played.Started, played.Channel, played.Initials, played.Programs, played.Profile, played.Client, played.Watched, played.Method, played.Failed, played.Why));

        // A refused start says the refusal rather than the end reason, under why the stream would have been changed.
        var entry = page.Items[0];
        (entry.PlayMethod, entry.Refusal, entry.EndReason, entry.ClientName, entry.ChannelName) = (null, "limit_source", "refused", "Silo Android", "");
        entry.Programs = [new() { Title = "Morning Report" }, new() { Title = "" }];
        entry.Reasons = [new() { Code = "interlaced" }];
        var refused = Assert.Single(P.Rows(page.Items, _ => ""));
        Assert.Equal(("101", (string?)null, "Morning Report", "Silo Android", (string?)null), (refused.Channel, refused.Initials, refused.Programs, refused.Client, refused.Method));
        Assert.Equal("The video is interlaced, so it is deinterlaced\nSource stream limit reached", refused.Why);
    }

    [Fact]
    public void RefusedStartsCanHaveSessionsButNoPlayMethods()
    {
        var totals = new AdminLiveInsights { Sessions = 1, Failed = 1, Failures = [new() { Code = "limit_source", Count = 1 }] };
        Assert.Empty(P.PlayMethods(totals));
        Assert.Equal("No play methods recorded.", P.PlayMethodsEmptyText(totals.Sessions));
        Assert.Equal("No Live sessions in this period.", P.PlayMethodsEmptyText(0));
    }

    // ── Sessions, a page at a time ───────────────────────────

    private static AdminLiveHistoryPage Page(string? next, params string[] ids) =>
        System.Text.Json.JsonSerializer.Deserialize<AdminLiveHistoryPage>(History(next, ids.Select(id => Entry(id)).ToArray()))!;

    [Fact]
    public async Task AListThatCannotBeReadLeavesTheTotalsAndRetryReadsItsPage()
    {
        var fail = true;
        var cursors = new List<string?>();
        var report = await AdminLiveInsightsReport.ReadAsync(_ => Task.FromResult(new AdminLiveInsights { Sessions = 3 }), (cursor, _) =>
        {
            cursors.Add(cursor);
            return fail ? Task.FromException<AdminLiveHistoryPage>(new InvalidDataException("history read failed"))
                : Task.FromResult(cursor == null ? Page("next", "s1") : Page(null, "s1", "s2"));
        });
        Assert.Equal((3L, 0, false, "history read failed"), (report.Totals.Sessions, report.PageCount, report.HasMore, report.HistoryError?.Message));

        fail = false;
        Assert.True(await report.LoadMoreAsync());
        Assert.Equal((1, true, null as Exception), (report.PageCount, report.HasMore, report.HistoryError));

        fail = true;
        Assert.False(await report.LoadMoreAsync());
        Assert.Equal(["s1"], report.Rows.Select(row => row.SessionId));
        Assert.Equal("history read failed", report.HistoryError?.Message);

        fail = false;
        Assert.True(await report.LoadMoreAsync());
        Assert.Equal(["s1", "s2"], report.Rows.Select(row => row.SessionId));
        Assert.False(report.HasMore);
        Assert.False(await report.LoadMoreAsync());
        Assert.Equal([null, null, "next", "next"], cursors);
    }

    [Fact]
    public async Task MalformedPagesLeaveTheRowsAndRetryCursorUntouched()
    {
        var response = Page("p2", "c");
        var report = await AdminLiveInsightsReport.ReadAsync(_ => Task.FromResult(new AdminLiveInsights()),
            (cursor, _) => Task.FromResult(cursor switch
            {
                null => Page("p2", "a"),
                "p2" => Page("p3", "b"),
                "p3" => response,
                _ => throw new InvalidOperationException(),
            }), pages: 2);

        async Task Reject(AdminListProblem problem)
        {
            Assert.False(await report.LoadMoreAsync());
            Assert.Equal(problem, Assert.IsType<AdminListInconsistentException>(report.HistoryError).Problem);
            Assert.Equal(["a", "b"], report.Rows.Select(row => row.SessionId));
            Assert.Equal((2, true), (report.PageCount, report.HasMore));
        }

        await Reject(AdminListProblem.RepeatedContinuation); // p2 -> p3 -> p2
        response = Page("p3", "c");
        await Reject(AdminListProblem.RepeatedContinuation);
        foreach (var cursor in new string?[] { null, "", " ", new('x', AdminPaging.MaxCursorLength + 1) })
        {
            response = Page(cursor, "c");
            response.Page!.HasMore = true;
            await Reject(AdminListProblem.MissingContinuation);
        }
        response = Page("p4", Enumerable.Repeat("c", AdminLiveInsightsApi.HistoryPageSize + 1).ToArray());
        await Reject(AdminListProblem.OversizedPage);
        response = Page("p4", "c", " ");
        await Reject(AdminListProblem.MissingIdentity);
        response = Page("p4");
        await Reject(AdminListProblem.InvalidPage);
        response = Page("p4", "a", "b");
        await Reject(AdminListProblem.InvalidPage);
        response = Page("p4", "c");
        response.Page!.HasMore = false;
        await Reject(AdminListProblem.InvalidPage);
        response = Page("p4", "b", "c");
        Assert.True(await report.LoadMoreAsync());
        Assert.Null(report.HistoryError);
        Assert.Equal(["a", "b", "c"], report.Rows.Select(row => row.SessionId));
        Assert.Equal(3, report.PageCount);
    }

    [Fact]
    public async Task AMalformedRefreshDoesNotReplaceTheCommittedPages()
    {
        var second = Page("p3", "b");
        var report = await AdminLiveInsightsReport.ReadAsync(_ => Task.FromResult(new AdminLiveInsights()),
            (cursor, _) => Task.FromResult(cursor == null ? Page("p2", "a") : second), pages: 2);
        second = Page("p2", "changed");
        var error = await Assert.ThrowsAsync<AdminListInconsistentException>(() => report.ReloadAsync(default));
        Assert.Equal(AdminListProblem.RepeatedContinuation, error.Problem);
        Assert.Equal(["a", "b"], report.Rows.Select(row => row.SessionId));
        Assert.Equal((2, true), (report.PageCount, report.HasMore));
    }

    [Fact]
    public async Task AFailedSummaryCancelsAndJoinsTheHeldHistoryRefresh()
    {
        var failure = new InvalidDataException("summary failed");
        var held = new TaskCompletionSource<AdminLiveHistoryPage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var fail = false;
        var historyToken = default(CancellationToken);
        var reads = new List<string?>();
        var report = await AdminLiveInsightsReport.ReadAsync(
            _ => fail ? Task.FromException<AdminLiveInsights>(failure) : Task.FromResult(new AdminLiveInsights()),
            (cursor, ct) =>
            {
                reads.Add(cursor);
                historyToken = ct;
                if (fail && cursor == null) return held.Task;
                return Task.FromResult(cursor == null ? Page("p2", "a") : Page(null, "b"));
            }, pages: 2);

        fail = true;
        var refresh = report.ReloadAsync(default);
        Assert.True(historyToken.IsCancellationRequested);
        Assert.False(refresh.IsCompleted);
        held.SetResult(Page("p2", "stale"));
        Assert.Same(failure, await Assert.ThrowsAsync<InvalidDataException>(() => refresh));
        Assert.Equal([null, "p2", null], reads);
        Assert.Equal(["a", "b"], report.Rows.Select(row => row.SessionId));
    }

    [Fact]
    public async Task ARefreshReadsAsDeepAgainAndKeepsTheRowsWhenItCannot()
    {
        var reads = new List<string?>();
        var totals = 0;
        var fail = false;
        var report = await AdminLiveInsightsReport.ReadAsync(_ => Task.FromResult(new AdminLiveInsights { Sessions = ++totals }), (cursor, _) =>
        {
            reads.Add(cursor);
            return fail ? Task.FromException<AdminLiveHistoryPage>(new InvalidDataException("no"))
                : Task.FromResult(cursor == null ? Page("p2", "a") : Page("p3", "b"));
        });
        await report.LoadMoreAsync();

        var again = await report.ReloadAsync(default);
        Assert.Equal((2L, 2, 2), (again.Totals.Sessions, again.PageCount, again.Rows.Count));
        Assert.Equal([null, "p2", null, "p2"], reads);

        fail = true;
        await Assert.ThrowsAsync<InvalidDataException>(() => again.ReloadAsync(default));
        Assert.Equal(2, again.Rows.Count);
    }

    [Fact]
    public async Task ASecondPressWhileAPageIsReadWaitsForTheSameRead()
    {
        var held = new TaskCompletionSource<AdminLiveHistoryPage>();
        var reads = 0;
        var report = await AdminLiveInsightsReport.ReadAsync(_ => Task.FromResult(new AdminLiveInsights()), (cursor, _) =>
        {
            reads++;
            return cursor == null ? Task.FromResult(Page("p2", "a")) : held.Task;
        });
        var first = report.LoadMoreAsync();
        var second = report.LoadMoreAsync();
        Assert.True(report.IsLoadingMore);
        Assert.Same(first, second);
        held.SetResult(Page(null, "b"));
        Assert.True(await first);
        Assert.Equal((2, false), (reads, report.IsLoadingMore));
    }
}
