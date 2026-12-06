using System.Net;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Admin;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Admin;

namespace SiloPlayer.Tests;

public sealed class AdminIssueSheetTests
{
    [Fact]
    public async Task ATimeoutOnTheCurrentReadReportsFailureInsteadOfLeavingTheSheetLoading()
    {
        using var kit = AdminMonitorKit.Create();
        using var authority = new AdminMonitorAuthority(kit.Client, kit.Auth);
        using var owner = authority.Capture();
        using var sheet = new AdminIssueSheet(new(kit.Client), owner, "one");
        bool? requestWasCancelled = null;
        kit.Http.Respond = (_, ct) =>
        {
            requestWasCancelled = ct.IsCancellationRequested;
            throw new TaskCanceledException("Synthetic timeout");
        };

        await sheet.RefreshAsync();
        Assert.Equal(false, requestWasCancelled);
        Assert.True(owner.IsCurrent);
        Assert.False(sheet.Loading);
        Assert.Null(sheet.Detail);
        Assert.Equal(AdminIssuesText.T("web.admin.issues.sheet.loadFailed"), sheet.Error);
    }

    [Fact]
    public async Task ReadsDetailAndTreatsDeletedAndOtherRefusalsDifferently()
    {
        using var kit = AdminMonitorKit.Create();
        using var authority = new AdminMonitorAuthority(kit.Client, kit.Auth);
        using var owner = authority.Capture();
        using var sheet = new AdminIssueSheet(new(kit.Client), owner, "one");
        Assert.True(sheet.Loading);
        kit.Http.Respond = (_, _) => Task.FromResult(AdminMonitorKit.Json("""{"id":"one","etag":"\"shown\"","status":"open"}"""));
        await sheet.RefreshAsync();
        Assert.Equal("\"shown\"", sheet.Detail?.ETag);
        Assert.False(sheet.Loading);
        kit.Http.Respond = (_, _) => Task.FromResult(AdminMonitorKit.Json("""{"detail":"Read refused."}""", HttpStatusCode.ServiceUnavailable));
        await sheet.RefreshAsync();
        Assert.Equal("Read refused.", sheet.Error);
        Assert.NotNull(sheet.Detail);
        kit.Http.Respond = (_, _) => Task.FromResult(AdminMonitorKit.Json("{}", HttpStatusCode.NotFound));
        await sheet.RefreshAsync();
        Assert.Equal("This issue was deleted.", sheet.Error);
        Assert.Null(sheet.Detail);
    }

    [Fact]
    public void PlaybackAndClientFactsKeepPresentValuesIncludingZero()
    {
        var playback = new AdminIssuePlayback
        {
            PlayMethod = "transcode", ClientName = "Desktop", ClientVersion = "1.2.3", AudioTrackIndex = 0,
            Subtitle = new("track", "eng", "subrip", "vtt", "external", "sidecar", false, false),
            SessionId = "sample", AdaptationReasons = ["bandwidth", "scale"],
        };
        var facts = AdminIssueSheet.PlaybackFacts(playback);
        Assert.Equal(["transcode", "Desktop 1.2.3", "ENG · SubRip · VTT", "0", "bandwidth, scale", "sample"], facts.Select(fact => fact.Value));
        var observations = AdminIssueSheet.ClientFacts(new(0, 0, "libmpv"));
        Assert.Equal(["0 ms", "0", "libmpv"], observations.Select(fact => fact.Value));
    }

    [Fact]
    public void ReporterAndAudienceUseNamesWithSafeFallbacks()
    {
        var issue = new AdminIssueDetail { Reports = [new() { Id = "one", ReporterName = "Avery" }] };
        var entry = new AdminIssueActivity { Author = "reporter", Audience = "report", ReportId = "one" };
        Assert.Equal("Avery", AdminIssueSheet.Author(issue, entry));
        Assert.Equal("Only Avery", AdminIssueSheet.Audience(issue, entry));
        Assert.Equal("Reporter", AdminIssueSheet.Author(issue, entry with { ReportId = "missing" }));
        Assert.Equal("Admin", AdminIssueSheet.Author(issue, entry with { Author = "admin" }));
        Assert.Equal("Issue tracker", AdminIssueSheet.Author(issue, entry with { Author = "tracker" }));
        Assert.Equal("Server", AdminIssueSheet.Author(issue, entry with { Author = "system" }));
        Assert.Equal("All reporters", AdminIssueSheet.Audience(issue, entry with { Audience = "reporters" }));
        Assert.Equal("Admins only", AdminIssueSheet.Audience(issue, entry with { Audience = "admins" }));
    }

    [Fact]
    public void ATrackerEntryIsByItsConnectionAndEachRelayStateHasItsOwnBadge()
    {
        var issue = new AdminIssueDetail();
        var entry = new AdminIssueActivity { Author = "tracker", Audience = "admins", AuthorName = "Jira" };
        Assert.Equal("Jira", AdminIssueSheet.Author(issue, entry));
        Assert.Equal("Issue tracker", AdminIssueSheet.Author(issue, entry with { AuthorName = "" }));
        Assert.Equal("Issue tracker", AdminIssueSheet.Author(issue, entry with { AuthorName = null }));

        Assert.Null(AdminIssueSheet.RelayStateLabel(entry));
        Assert.Equal("Sending to tracker", AdminIssueSheet.RelayStateLabel(entry with { RelayState = "pending" }));
        Assert.Equal("Sent to tracker", AdminIssueSheet.RelayStateLabel(entry with { RelayState = "sent" }));
        Assert.Equal("Not confirmed by tracker", AdminIssueSheet.RelayStateLabel(entry with { RelayState = "failed" }));
        Assert.Equal("Not sent to tracker", AdminIssueSheet.RelayStateLabel(entry with { RelayState = "canceled" }));
        Assert.Null(AdminIssueSheet.RelayStateLabel(entry with { RelayState = "somethingNew" }));
    }

    [Theory]
    [InlineData("https://tracker.invalid/issue/1", true)]
    [InlineData("http://tracker.invalid/issue/1", true)]
    [InlineData("file:///C:/test", false)]
    [InlineData("javascript:alert(1)", false)]
    [InlineData("/issue/1", false)]
    public void TrackerLinkAcceptsOnlyAbsoluteHttpUrls(string value, bool valid) =>
        Assert.Equal(valid, AdminIssueSheet.TrackerLink(value) != null);
}
