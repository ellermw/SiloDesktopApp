using System.Net;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Admin;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Admin;

namespace SiloPlayer.Tests;

public sealed class AdminSubtitleJobsTests
{
    [Fact]
    public async Task WireUsesOpaqueIdsAndCursorAndPreservesMissingContinuationTotal()
    {
        using var kit = AdminMonitorKit.Create();
        using var authority = new AdminMonitorAuthority(kit.Client, kit.Auth);
        using var lease = authority.Capture();
        var api = new AdminMonitorApi(kit.Client);
        kit.Http.Respond = (request, _) =>
        {
            var uri = request.RequestUri!;
            var response = uri.PathAndQuery switch
            {
                "/api/v2/admin/subtitle-jobs?limit=10&cursor=scope%2F%2B%3D" => AdminMonitorKit.Json("""
                    {"items":[{"id":"9007199254740993","media_file_id":"42","title":"Example","requester":"alex",
                    "kind":"translate","status":"running","language":"de","progress":0.5,"updated_at":"2026-01-02T03:04:05.678Z"}],
                    "page":{"has_more":false}}
                    """),
                "/api/v2/admin/subtitle-jobs/history?period=month" => AdminMonitorKit.Json("""
                    {"recent":[],"completed":12,"failed":4,"languages":[{"language":"","completed":6}]}
                    """),
                "/api/v2/admin/subtitle-jobs/9007199254740993/cancel" when request.Method == HttpMethod.Post &&
                    request.Content == null => new HttpResponseMessage(HttpStatusCode.NoContent),
                _ => throw new InvalidOperationException("Unexpected subtitle monitor request " + uri.PathAndQuery),
            };
            return Task.FromResult(response);
        };
        var page = await api.ListSubtitleJobsAsync(lease, "scope/+=");
        Assert.Null(page.Total);
        Assert.False(page.Page.HasMore);
        var job = Assert.Single(page.Items);
        Assert.Equal("9007199254740993", job.Id);
        Assert.Equal("42", job.MediaFileId);
        Assert.Equal(0.5, job.Progress);
        var history = await api.GetSubtitleJobHistoryAsync(lease, AdminSubtitleJobPeriod.Month);
        Assert.Equal(12, history.Completed);
        Assert.Equal(4, history.Failed);
        Assert.Equal(6, Assert.Single(history.Languages).Completed);
        Assert.False(AdminSubtitleJobsPresentation.IsHistoryEmpty(history));
        Assert.True(AdminSubtitleJobsPresentation.IsHistoryEmpty(new()));
        await api.CancelSubtitleJobAsync(lease, job.Id);
    }

    [Theory]
    [InlineData("""{"items":null,"page":{"has_more":false},"total":1}""")]
    [InlineData("""{"items":[null],"page":{"has_more":false}}""")]
    [InlineData("""{"items":[],"page":null}""")]
    [InlineData("""{"items":[]}""")]
    public async Task RejectsMalformedFirstAndContinuationPages(string body)
    {
        using var kit = AdminMonitorKit.Create();
        using var authority = new AdminMonitorAuthority(kit.Client, kit.Auth);
        using var lease = authority.Capture();
        var api = new AdminMonitorApi(kit.Client);
        kit.Http.Respond = (_, _) => Task.FromResult(AdminMonitorKit.Json(body));
        await Assert.ThrowsAsync<InvalidDataException>(() => api.ListSubtitleJobsAsync(lease));
        await Assert.ThrowsAsync<InvalidDataException>(() => api.ListSubtitleJobsAsync(lease, "next"));
    }

    [Theory]
    [InlineData("""{"recent":null,"languages":[]}""")]
    [InlineData("""{"recent":[null],"languages":[]}""")]
    [InlineData("""{"recent":[],"languages":null}""")]
    [InlineData("""{"recent":[],"languages":[null]}""")]
    public async Task RejectsMalformedHistory(string body)
    {
        using var kit = AdminMonitorKit.Create();
        using var authority = new AdminMonitorAuthority(kit.Client, kit.Auth);
        using var lease = authority.Capture();
        var api = new AdminMonitorApi(kit.Client);
        kit.Http.Respond = (_, _) => Task.FromResult(AdminMonitorKit.Json(body));
        await Assert.ThrowsAsync<InvalidDataException>(() => api.GetSubtitleJobHistoryAsync(lease, AdminSubtitleJobPeriod.Day));
    }

    [Fact]
    public void PresentationAndNavigationPreserveUnfamiliarValuesAndSubtitleViewSemantics()
    {
        var row = new AdminSubtitleJob { MediaFileId = "42", Season = 2, Episode = 3, Status = "cancelled", Kind = "proofread" };
        Assert.Equal("File 42 · S02E03", AdminSubtitleJobsPresentation.JobTitle(row));
        Assert.Equal("Automatic", AdminSubtitleJobsPresentation.Language(row.Language));
        Assert.Equal("proofread", AdminSubtitleJobsPresentation.Kind(row));
        Assert.Equal("cancelled", AdminSubtitleJobsPresentation.Status(row));
        Assert.Equal("Unknown requester", AdminSubtitleJobsPresentation.Requester(row));
        Assert.Contains(AdminNavigation.SearchGroups("transcription", _ => true).SelectMany(group => group.Pages),
            page => page.Route == AdminRoute.Insights);
        var location = new AdminRouteRequest(AdminRoute.Insights)
            .WithQuery("view", AdminSubtitleJobsPresentation.View).WithQuery("range", "7d");
        var changed = AdminInsightsFilters.WithTab(location, AdminInsightsTab.Playback);
        Assert.Null(changed.Get("view"));
        Assert.Equal("7d", changed.Get("range"));
    }
}
