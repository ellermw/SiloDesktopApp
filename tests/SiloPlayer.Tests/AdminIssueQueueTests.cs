using System.Net;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Admin;

namespace SiloPlayer.Tests;

public sealed class AdminIssueQueueTests
{
    [Fact]
    public async Task ATimeoutOnTheCurrentReadReportsFailureAndCanBeRetried()
    {
        using var kit = AdminMonitorKit.Create();
        using var authority = new AdminMonitorAuthority(kit.Client, kit.Auth);
        using var owner = authority.Capture();
        using var queue = new AdminIssueQueue(new(kit.Client), owner, new(AdminRoute.IssueQueue));
        bool? requestWasCancelled = null;
        kit.Http.Respond = (_, ct) =>
        {
            requestWasCancelled = ct.IsCancellationRequested;
            throw new TaskCanceledException("Synthetic timeout");
        };

        await queue.RefreshAsync();
        Assert.Equal(false, requestWasCancelled);
        Assert.True(owner.IsCurrent);
        Assert.False(queue.Loading);
        Assert.Empty(queue.Rows);
        Assert.NotNull(queue.Error);

        kit.Http.Respond = (_, _) => Task.FromResult(Page("one", null));
        await queue.RefreshAsync();
        Assert.Null(queue.Error);
        Assert.Equal("one", Assert.Single(queue.Rows).Id);
    }

    [Fact]
    public async Task FollowsOnlyUnvisitedCursorsDeduplicatesRowsAndKeepsRowsOnMoreError()
    {
        using var kit = AdminMonitorKit.Create();
        using var authority = new AdminMonitorAuthority(kit.Client, kit.Auth);
        using var owner = authority.Capture();
        using var queue = new AdminIssueQueue(new(kit.Client), owner, new(AdminRoute.IssueQueue));
        var calls = 0;
        kit.Http.Respond = (_, _) => Task.FromResult(++calls switch
        {
            1 => Page("one", "first"),
            2 => AdminMonitorKit.Json("""{"detail":"Queue busy."}""", HttpStatusCode.Conflict),
            3 => Page("one", "second"),
            _ => Page("two", "first"),
        });
        await queue.RefreshAsync();
        Assert.Equal("one", Assert.Single(queue.Rows).Id);
        await queue.MoreAsync();
        Assert.Single(queue.Rows);
        Assert.Equal("first", queue.NextCursor);
        Assert.NotNull(queue.Error);
        await queue.MoreAsync();
        Assert.Single(queue.Rows);
        await queue.MoreAsync();
        Assert.Equal(["one", "two"], queue.Rows.Select(row => row.Id));
        Assert.Null(queue.NextCursor);
        await queue.MoreAsync();
        Assert.Equal(4, calls);
        Assert.All(kit.Http.Requests, request => Assert.Contains("limit=25", request));
    }

    [Fact]
    public async Task SameTabKeepsRowsWhileFilteringAndRetiredReadsCannotReplaceANewerTab()
    {
        using var kit = AdminMonitorKit.Create();
        using var authority = new AdminMonitorAuthority(kit.Client, kit.Auth);
        using var owner = authority.Capture();
        var request = new AdminRouteRequest(AdminRoute.IssueQueue).WithQuery("content_id", "show");
        using var queue = new AdminIssueQueue(new(kit.Client), owner, request);
        var obsolete = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var newest = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        kit.Http.Respond = (message, _) => message.RequestUri!.Query.Contains("q=slow") ? obsolete.Task :
            message.RequestUri.Query.Contains("status=resolved") ? newest.Task : Task.FromResult(Page("episode", "first"));
        await queue.RefreshAsync();
        Assert.Equal("Series", queue.TitleFilterName());
        Assert.True(queue.Filtered);
        var search = queue.SetFilterAsync(queue.Filter with { Search = "slow" });
        Assert.True(queue.Loading);
        Assert.Single(queue.Rows);
        var tab = queue.SetFilterAsync(queue.Filter with { Status = "resolved", Search = null });
        Assert.Empty(queue.Rows);
        newest.SetResult(Page("resolved", null));
        await tab;
        obsolete.SetResult(Page("old", null));
        await search;
        Assert.Equal("resolved", Assert.Single(queue.Rows).Id);
        Assert.False(queue.Loading);
        Assert.Null(queue.Error);
        Assert.Equal("show", queue.Filter.ContentId);
    }

    private static HttpResponseMessage Page(string id, string? cursor) => AdminMonitorKit.Json(System.Text.Json.JsonSerializer.Serialize(new
    {
        items = new[] { new { id, target = new { kind = "episode", content_id = "ep", series_id = "show", title = "Series" } } },
        page = new { has_more = cursor != null, next_cursor = cursor },
    }));
}
