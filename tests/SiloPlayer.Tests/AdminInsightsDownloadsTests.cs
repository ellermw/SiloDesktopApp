using System.Globalization;
using System.Net;
using System.Text.Json;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Admin;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Admin;
using P = SiloPlayer.Core.Services.Admin.AdminInsightsDownloadsPresentation;

namespace SiloPlayer.Tests;

/// <summary>
/// Insights › Downloads (official 8007b626d, #6964): the tab's gate, the request shape of GET /api/v2/admin/media-transfers, cursor paging
/// and what each cell of the table says. Synthetic data only.
/// </summary>
public sealed class AdminInsightsDownloadsTests
{
    private sealed class CultureScope : IDisposable
    {
        private readonly CultureInfo _previous = CultureInfo.CurrentCulture;
        public CultureScope() => CultureInfo.CurrentCulture = new CultureInfo("en-US");
        public void Dispose() => CultureInfo.CurrentCulture = _previous;
    }

    private const string Path = "/api/v2/admin/media-transfers";

    private static AdminMediaTransfer Transfer(string id = "1", Action<AdminMediaTransfer>? configure = null)
    {
        var transfer = new AdminMediaTransfer
        {
            Id = id, UserId = "7", Username = "alex", MediaFileId = "101", MediaTitle = "Dune", Kind = "direct_download",
            FileSize = 4_700_000_000, BytesSent = 1_200_000_000, RequestCount = 12, StartedAt = "2026-12-25T18:30:05Z",
            LastByteAt = "2026-12-25T18:42:35Z", PlaybackPace = 1.26, ClientName = "Silo Android", ClientVersion = "1.3.0",
            UserAgent = "SiloAndroid/1.3.0", ClientIp = "203.0.113.7",
        };
        configure?.Invoke(transfer);
        return transfer;
    }

    private static AdminMediaTransferPage Page(string? next, params AdminMediaTransfer[] items) =>
        new() { Items = [.. items], Page = new AdminMediaTransferCursor { HasMore = next != null, NextCursor = next } };

    private static AdminInsightsDownloadRow Row(AdminMediaTransfer transfer, string tz = "America/New_York") =>
        Assert.Single(P.Rows([transfer], tz, value => value.ToString("yyyy-MM-dd HH:mm:ss zzz", CultureInfo.InvariantCulture)));

    // ── Gate and location ────────────────────────────────────

    [Fact]
    public void TheTabSitsBetweenBandwidthAndAiUsageAndOnlyWhereTheServerReportsIt()
    {
        Assert.Equal(["activity", "playback", "titles", "library", "people", "devices", "bandwidth", "downloads", "ai"],
            AdminInsightsTabs.Shown(problems: false, downloads: true).Select(tab => tab.Wire()));
        Assert.DoesNotContain(AdminInsightsTab.Downloads, AdminInsightsTabs.Shown(problems: true));
        Assert.Equal(AdminInsightsTabs.Ordered, AdminInsightsTabs.Shown(problems: true, downloads: true, liveTv: true));
        Assert.Equal(AdminInsightsTab.Activity, AdminInsightsTabs.Effective(AdminInsightsTab.Downloads, problems: true));
        Assert.Equal(AdminInsightsTab.Downloads, AdminInsightsTabs.Effective(AdminInsightsTab.Downloads, problems: false, downloads: true));
        Assert.True(AdminInsightsTabs.TryParse("downloads", out var parsed) && parsed == AdminInsightsTab.Downloads);
        // Range, custom dates, account and time zone; no library.
        var tab = AdminInsightsTab.Downloads;
        Assert.Equal((true, false, true, true), (tab.ShowsToolbar(), tab.ShowsLibraryFilter(), tab.ShowsAccountFilter(), tab.ShowsTimezoneFilter()));
    }

    [Theory]
    [InlineData("", false)]
    [InlineData(",\"downloads\":false", false)]
    [InlineData(",\"downloads\":true", true)]
    public void AServerWithoutTheCapabilityMemberHasNoDownloads(string member, bool expected)
    {
        var json = "{\"allowed\":true,\"available\":true,\"breakdowns\":true,\"library\":true,\"node_egress_daily\":true,\"profile_filter\":true," +
            "\"revision\":\"r\",\"state\":\"available\",\"titles\":true" + member + "}";
        Assert.Equal(expected, JsonSerializer.Deserialize<AdminInsightsCapabilities>(json)!.Downloads);
    }

    // ── Request shape ────────────────────────────────────────

    [Fact]
    public void TheReadSendsOnlyTheParametersTheRouteAccepts()
    {
        // A library, a profile and a refresh are never sent: the route answers 422 to anything it does not know.
        var window = new AdminInsightsWindow { Range = AdminInsightsRange.Days30, Tz = "America/New_York", LibraryId = "4", ProfileId = "p1" };
        Assert.Equal(Path + "?range=30d&tz=America%2FNew_York&limit=50", AdminInsightsApi.DownloadsPath(window));
        Assert.Equal(Path + "?range=30d&tz=America%2FNew_York&user_id=7&active=true&limit=50",
            AdminInsightsApi.DownloadsPath(window with { UserId = "7" }, active: true));
        Assert.Equal(Path + "?range=all&tz=UTC&at_playback_speed=true&limit=50&cursor=a%2Fb%3D",
            AdminInsightsApi.DownloadsPath(new() { Range = AdminInsightsRange.All }, atPlaybackSpeed: true, cursor: "a/b="));
        Assert.Equal(Path + "?range=custom&tz=UTC&from_date=2026-12-01&to_date=2026-12-15&limit=50",
            AdminInsightsApi.DownloadsPath(new() { Range = AdminInsightsRange.Custom, FromDate = "2026-12-01", ToDate = "2026-12-15" }));
        Assert.Throws<ArgumentException>(() => AdminInsightsApi.DownloadsPath(new() { UserId = "abc" }));
    }

    [Fact]
    public async Task APageIsReadWithItsNullsAndAMissingRouteIsUnsupported()
    {
        using var kit = AdminMonitorKit.Create();
        using var authority = new AdminMonitorAuthority(kit.Client, kit.Auth);
        var api = new AdminInsightsApi(kit.Client);
        const string body = """
            {"items":[{"id":"9","user_id":"7","username":"alex","media_file_id":"101","media_title":"","kind":"later_kind","file_size":null,"bytes_sent":10,
            "request_count":1,"active":true,"open_requests":1,"started_at":"2026-12-25T18:30:05Z","last_byte_at":null,"ended_at":null,"playback_pace":null,"at_playback_speed":false}],
            "page":{"has_more":true,"next_cursor":"c2"}}
            """;
        kit.Http.Respond = (request, _) => Task.FromResult(request.RequestUri!.Query.Contains("cursor=c2", StringComparison.Ordinal)
            ? new HttpResponseMessage(HttpStatusCode.NotFound) : AdminMonitorKit.Json(body));
        using var lease = authority.Capture();
        var window = new AdminInsightsWindow();

        var page = await api.GetDownloadsAsync(lease, window);
        var item = Assert.Single(page.Items);
        Assert.Equal(("9", "later_kind", (long?)null, (double?)null, (string?)null, (string?)null), (item.Id, item.Kind, item.FileSize, item.PlaybackPace, item.ClientName, item.SeriesTitle));
        Assert.True(page.Page is { HasMore: true, NextCursor: "c2" });
        var missing = await Assert.ThrowsAsync<AdminInsightsUnsupportedException>(() => api.GetDownloadsAsync(lease, window, cursor: "c2"));
        Assert.Equal(Path, missing.Path);
        Assert.Equal(["GET " + AdminInsightsApi.DownloadsPath(window), "GET " + AdminInsightsApi.DownloadsPath(window, cursor: "c2")], kit.Http.Requests.ToArray());
    }

    // ── Paging ───────────────────────────────────────────────

    [Fact]
    public async Task LoadMoreAppendsTheNextPageOfTheCursorOnce()
    {
        var cursors = new List<string?>();
        var held = new TaskCompletionSource<AdminMediaTransferPage>();
        var pages = await AdminInsightsDownloadPages.ReadAsync((cursor, _) =>
        {
            cursors.Add(cursor);
            return cursor == null ? Task.FromResult(Page("c2", Transfer("1"), Transfer("2"))) : held.Task;
        }, pages: 1);
        Assert.Equal((1, true, false), (pages.PageCount, pages.HasMore, pages.IsLoadingMore));
        var first = pages.LoadMoreAsync();
        var second = pages.LoadMoreAsync();
        Assert.Same(first, second);
        Assert.True(pages.IsLoadingMore);
        // The row the first page already held is not listed twice.
        held.SetResult(Page(null, Transfer("2"), Transfer("3")));
        Assert.True(await first);
        Assert.Equal(["1", "2", "3"], pages.Rows.Select(row => row.Id));
        Assert.Equal((2, false, false), (pages.PageCount, pages.HasMore, pages.IsLoadingMore));
        Assert.False(await pages.LoadMoreAsync());
        Assert.Equal([null, "c2"], cursors);
    }

    [Fact]
    public async Task AFailedNextPageKeepsTheRowsAndIsReadAgainAndACancelledOneSaysNothing()
    {
        var fail = true;
        var cursors = new List<string?>();
        var pages = await AdminInsightsDownloadPages.ReadAsync((cursor, ct) =>
        {
            cursors.Add(cursor);
            ct.ThrowIfCancellationRequested();
            if (cursor == null) return Task.FromResult(Page("c2", Transfer("1")));
            return fail ? Task.FromException<AdminMediaTransferPage>(new ApiException("internal_error", "Synthetic failure", 500)) : Task.FromResult(Page(null, Transfer("2")));
        }, pages: 1);

        Assert.False(await pages.LoadMoreAsync(new CancellationToken(canceled: true)));
        Assert.Null(pages.MoreError);
        Assert.False(await pages.LoadMoreAsync());
        Assert.IsType<ApiException>(pages.MoreError);
        Assert.Equal(["1"], pages.Rows.Select(row => row.Id));
        Assert.True(pages.HasMore);
        fail = false;
        Assert.True(await pages.LoadMoreAsync());
        Assert.Null(pages.MoreError);
        Assert.Equal(["1", "2"], pages.Rows.Select(row => row.Id));
        Assert.Equal([null, "c2", "c2", "c2"], cursors);
    }

    [Fact]
    public async Task CancelledLoadMoreCannotInterfereWithANewMount()
    {
        using var closed = new CancellationTokenSource();
        var old = new TaskCompletionSource<AdminMediaTransferPage>();
        var current = new TaskCompletionSource<AdminMediaTransferPage>();
        var pages = await AdminInsightsDownloadPages.ReadAsync((cursor, ct) => cursor == null
            ? Task.FromResult(Page("c2", Transfer("1"))) : ct == closed.Token ? old.Task : current.Task, 1);
        var cancelled = pages.LoadMoreAsync(closed.Token);
        closed.Cancel();
        Assert.False(pages.IsLoadingMore);
        var retry = pages.LoadMoreAsync();
        old.SetResult(Page(null, Transfer("stale")));
        Assert.False(await cancelled);
        Assert.True(pages.IsLoadingMore);
        Assert.Null(pages.MoreError);
        current.SetResult(Page(null, Transfer("2")));
        Assert.True(await retry);
        Assert.Equal(["1", "2"], pages.Rows.Select(row => row.Id));
        Assert.Equal(2, pages.PageCount);
    }

    [Fact]
    public async Task HasMoreNeedsAUsableBoundedCursor()
    {
        foreach (var cursor in new string?[] { null, "", " ", new('x', AdminPaging.MaxCursorLength + 1) })
        {
            var bad = Page(cursor, Transfer());
            bad.Page!.HasMore = true;
            var error = await Assert.ThrowsAsync<AdminListInconsistentException>(() =>
                AdminInsightsDownloadPages.ReadAsync((_, _) => Task.FromResult(bad), 1));
            Assert.Equal(AdminListProblem.MissingContinuation, error.Problem);
        }
    }

    [Fact]
    public async Task AnEmptyFirstPageWithMoreOrATerminalPageWithACursorIsRejected()
    {
        var terminal = Page("c2", Transfer());
        terminal.Page!.HasMore = false;
        foreach (var bad in new[] { Page("c2"), terminal })
        {
            var error = await Assert.ThrowsAsync<AdminListInconsistentException>(() =>
                AdminInsightsDownloadPages.ReadAsync((_, _) => Task.FromResult(bad), 1));
            Assert.Equal(AdminListProblem.InvalidPage, error.Problem);
        }
    }

    [Fact]
    public async Task BadContinuationPagesDoNotChangeTheListOrConsumeTheRetryCursor()
    {
        var response = Page("c2", Transfer("3"));
        var pages = await AdminInsightsDownloadPages.ReadAsync((cursor, _) => Task.FromResult(cursor switch
        {
            null => Page("c2", Transfer("1")),
            "c2" => Page("c3", Transfer("2")),
            "c3" => response,
            _ => throw new InvalidOperationException(),
        }), 2);

        async Task Reject(AdminListProblem problem)
        {
            Assert.False(await pages.LoadMoreAsync());
            Assert.Equal(problem, Assert.IsType<AdminListInconsistentException>(pages.MoreError).Problem);
            Assert.Equal(["1", "2"], pages.Rows.Select(row => row.Id));
            Assert.Equal((2, true), (pages.PageCount, pages.HasMore));
        }

        await Reject(AdminListProblem.RepeatedContinuation); // c2 -> c3 -> c2
        response = Page("c3", Transfer("3"));
        await Reject(AdminListProblem.RepeatedContinuation);
        response = Page("", Transfer("3"));
        await Reject(AdminListProblem.MissingContinuation);
        response = Page("c4", Enumerable.Repeat(Transfer("3"), AdminInsightsApi.DownloadsPageSize + 1).ToArray());
        await Reject(AdminListProblem.OversizedPage);
        response = Page("c4");
        await Reject(AdminListProblem.InvalidPage);
        response = Page("c4", Transfer("1"), Transfer("2"));
        await Reject(AdminListProblem.InvalidPage);
        response = Page("c4", Transfer("3"));
        response.Page!.HasMore = false;
        await Reject(AdminListProblem.InvalidPage);
        response = Page("c4", Transfer("2"), Transfer("3"));
        Assert.True(await pages.LoadMoreAsync());
        Assert.Null(pages.MoreError);
        Assert.Equal(["1", "2", "3"], pages.Rows.Select(row => row.Id));
        Assert.Equal(3, pages.PageCount);
    }

    [Fact]
    public async Task AReReadGoesAsDeepAsWhatWasOnScreenAndFailsAsAWhole()
    {
        var cursors = new List<string?>();
        Task<AdminMediaTransferPage> Fetch(string? cursor, CancellationToken _)
        {
            cursors.Add(cursor);
            return Task.FromResult(cursor switch
            {
                null => Page("c2", Transfer("1")),
                "c2" => Page("c3", Transfer("2")),
                _ => Page(null, Transfer("3")),
            });
        }
        var two = await AdminInsightsDownloadPages.ReadAsync(Fetch, pages: 2);
        Assert.Equal((2, true), (two.PageCount, two.HasMore));
        Assert.Equal([null, "c2"], cursors);
        // A list that has become shorter stops where it ends.
        var all = await AdminInsightsDownloadPages.ReadAsync(Fetch, pages: 9);
        Assert.Equal((3, false), (all.PageCount, all.HasMore));
        await Assert.ThrowsAsync<ApiException>(() => AdminInsightsDownloadPages.ReadAsync(
            (cursor, _) => cursor == null ? Task.FromResult(Page("c2", Transfer("1"))) : Task.FromException<AdminMediaTransferPage>(new ApiException("internal_error", "Synthetic", 500)), pages: 2));
    }

    [Fact]
    public async Task TheReaderHandsBackTheHeldResultOfAKeyOnly()
    {
        using var kit = AdminMonitorKit.Create();
        using var authority = new AdminMonitorAuthority(kit.Client, kit.Auth);
        using var lease = authority.Capture();
        using var reader = new AdminInsightsReader<AdminInsightsDownloadPages>(lease, keepPrevious: true);
        Assert.Null(reader.Cached("a"));
        await reader.Request("a", ct => AdminInsightsDownloadPages.ReadAsync((_, _) => Task.FromResult(Page(null, Transfer())), 1, ct));
        Assert.Same(reader.View.Data, reader.Cached("a"));
        reader.Invalidate();
        Assert.NotNull(reader.Cached("a"));
        Assert.Null(reader.Cached("b"));
    }

    // ── Cells ────────────────────────────────────────────────

    [Fact]
    public void ARowSaysWhatTheOfficialRowSays()
    {
        using var _ = new CultureScope();
        var row = Row(Transfer());
        Assert.Equal("2026-12-25 13:30:05 -05:00", row.Started);
        Assert.Equal(AdminPlaybackHistoryPresentation.FormatDuration(750), row.Duration);
        Assert.Equal(("Dune", null, "Direct download"), (row.Title, row.Episode, row.Kind));
        Assert.Equal(("alex", "203.0.113.7"), (row.Account, row.Address));
        Assert.Equal(("Silo Android", "1.3.0", "SiloAndroid/1.3.0"), (row.App, row.AppVersion, row.UserAgent));
        Assert.Equal(("1.2 GB (4.7 GB file)", "12 requests"), (row.Sent, row.Requests));
        Assert.Equal(("1.3× playback speed", false, false), (row.Speed, row.AtPlaybackSpeed, row.Active));
    }

    [Fact]
    public void MissingValuesFallBackAsTheOfficialRowDoes()
    {
        using var _ = new CultureScope();
        var row = Row(Transfer(configure: transfer =>
        {
            transfer.Username = ""; transfer.MediaTitle = ""; transfer.ClientName = null; transfer.ClientIp = null; transfer.FileSize = null;
            transfer.LastByteAt = null; transfer.PlaybackPace = null; transfer.RequestCount = 1; transfer.Active = true;
        }));
        Assert.Equal(("File #101", null), (row.Title, row.Episode));
        Assert.Equal(("—", null), (row.Account, row.Address));
        // Without an app name the user agent stands in, and neither version nor agent repeats under it.
        Assert.Equal(("SiloAndroid/1.3.0", null, null), (row.App, row.AppVersion, row.UserAgent));
        Assert.Equal(("1.2 GB", "1 request", "—", "0m", true), (row.Sent, row.Requests, row.Speed, row.Duration, row.Active));
        Assert.Equal("Unknown app", Row(Transfer(configure: transfer => { transfer.ClientName = ""; transfer.UserAgent = null; })).App);
        Assert.Equal("0m", Row(Transfer(configure: transfer => transfer.LastByteAt = transfer.StartedAt)).Duration);
    }

    [Fact]
    public void AnEpisodeLeadsWithItsSeries()
    {
        var row = Row(Transfer(configure: transfer => { transfer.SeriesTitle = "Severance"; transfer.MediaTitle = "Good News About Hell"; }));
        Assert.Equal(("Severance", "Good News About Hell"), (row.Title, row.Episode));
        Assert.Null(Row(Transfer(configure: transfer => { transfer.SeriesTitle = "Severance"; transfer.MediaTitle = ""; })).Episode);
    }

    [Theory]
    [InlineData("direct_download", "Direct download")]
    [InlineData("managed_download", "Silo app download")]
    [InlineData("jellyfin_download", "Jellyfin download")]
    [InlineData("proxy_download", "Served by proxy")]
    [InlineData("other", "Other file request")]
    [InlineData("something_new", "Other file request")]
    public void EveryKindIsNamed(string kind, string label) => Assert.Equal(label, P.KindLabel(kind));

    [Theory]
    [InlineData(1.0, "1× playback speed")]
    [InlineData(0.54, "0.5× playback speed")]
    [InlineData(9.96, "10× playback speed")]
    [InlineData(42.4, "42× playback speed")]
    [InlineData(1234.5, "1,235× playback speed")]
    public void SpeedHasOneDecimalAtMostUnderTenAndNoneFromTen(double pace, string expected)
    {
        using var _ = new CultureScope();
        Assert.Equal(expected, P.Speed(pace));
    }

    [Fact]
    public void StartTimesAreOnTheClockOfTheChosenZone()
    {
        var instant = new DateTimeOffset(2026, 7, 1, 23, 30, 0, TimeSpan.Zero);
        Assert.Equal((TimeSpan.FromHours(9), 2), (P.InZone(instant, "Asia/Tokyo").Offset, P.InZone(instant, "Asia/Tokyo").Day));
        Assert.Equal(TimeSpan.Zero, P.InZone(instant, "UTC").Offset);
        // A zone this machine does not know: its own clock.
        Assert.Equal(instant.ToLocalTime().DateTime, P.InZone(instant, "Nowhere/Else").DateTime);
        Assert.Equal("not a time", Row(Transfer(configure: transfer => transfer.StartedAt = "not a time")).Started);
    }

    [Fact]
    public void EmptyAndViewWordingFollowTheOfficialTab()
    {
        Assert.Equal("No downloads in this period", P.EmptyText(AdminInsightsDownloadsView.All, userId: null));
        Assert.Equal("No matching downloads in this period", P.EmptyText(AdminInsightsDownloadsView.All, userId: 7));
        Assert.Equal("No matching downloads in this period", P.EmptyText(AdminInsightsDownloadsView.Active, userId: null));
        Assert.Equal(["All", "Active", "Playback speed"], P.Views.Select(P.ViewLabel));
    }

    [Fact]
    public void TheInsightsPageIsFoundByDownloads()
        => Assert.Contains(AdminNavigation.Search("downloads"), page => page.Route == AdminRoute.Insights);
}
