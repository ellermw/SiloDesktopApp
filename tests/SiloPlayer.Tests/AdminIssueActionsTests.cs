using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Admin;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Admin;

namespace SiloPlayer.Tests;

public sealed class AdminIssueActionsTests
{
    private sealed class Scope : IDisposable
    {
        internal readonly AdminMonitorKit Kit = AdminMonitorKit.Create();
        internal readonly AdminMonitorAuthority Authority;
        internal readonly MonitorAuthorityLease Owner;
        internal readonly AdminIssueSheet Sheet;
        internal string? SentTag;
        internal int Reads;

        internal Scope()
        {
            Authority = new(Kit.Client, Kit.Auth);
            Owner = Authority.Capture();
            Sheet = new(new(Kit.Client), Owner, "one");
        }

        internal void Serve(Func<HttpResponseMessage> answer)
        {
            Kit.Http.Respond = (request, _) =>
            {
                if (request.Method == HttpMethod.Get)
                {
                    Reads++;
                    return Task.FromResult(AdminMonitorKit.Json("""{"id":"one","etag":"\"current\"","status":"open"}"""));
                }
                SentTag = request.Headers.IfMatch.SingleOrDefault()?.ToString();
                return Task.FromResult(answer());
            };
        }

        public void Dispose()
        {
            Sheet.Dispose();
            Owner.Dispose();
            Authority.Dispose();
            Kit.Dispose();
        }
    }

    private static AdminIssueDetail Reviewed(string status = "open", string? etag = "\"opened\"") => new()
    {
        Id = "one", ETag = etag, Status = status,
        Reports = [new() { Id = "r1", ReporterName = "Avery" }],
        Tracker = new() { State = "failed" },
    };

    [Theory]
    [InlineData(AdminIssueCommand.Resolve, "open", "resolved", "  Repaired subtitles.  ", "Repaired subtitles.")]
    [InlineData(AdminIssueCommand.Dismiss, "open", "dismissed", " ", null)]
    [InlineData(AdminIssueCommand.Reopen, "resolved", "open", null, null)]
    public async Task StatusCommandsSendTheReviewedValidatorAndOnlyNonemptyNotes(
        AdminIssueCommand command, string from, string to, string? note, string? sentNote)
    {
        using var scope = new Scope();
        scope.Serve(() => AdminMonitorKit.Json("""{"id":"one","status":"open"}"""));
        await scope.Sheet.RefreshAsync();
        Assert.Equal("\"current\"", scope.Sheet.Detail?.ETag);
        var refreshes = 0;
        var result = await scope.Sheet.ActAsync(command, Reviewed(from), note,
            refreshSurfaces: () => { refreshes++; return Task.CompletedTask; });
        Assert.True(result.Accepted);
        Assert.Equal("\"opened\"", scope.SentTag);
        Assert.Equal(2, scope.Reads);
        Assert.Equal(1, refreshes);
        var index = Array.FindIndex(scope.Kit.Http.Requests.ToArray(), request => request.StartsWith("PATCH ", StringComparison.Ordinal));
        Assert.True(index >= 0);
        using var payload = JsonDocument.Parse(scope.Kit.Http.Bodies.ToArray()[index]!);
        Assert.Equal(to, payload.RootElement.GetProperty("status").GetString());
        Assert.Equal(sentNote, payload.RootElement.TryGetProperty("note", out var sent) ? sent.GetString() : null);
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("r1", "r1")]
    [InlineData("retired", null)]
    public async Task RepliesSendTrimmedTextToTheReviewedRecipientWhenPresent(string? recipient, string? expected)
    {
        using var scope = new Scope();
        scope.Serve(() => AdminMonitorKit.Json("""{"id":"activity","body":"Reply"}""", HttpStatusCode.Created));
        Assert.True((await scope.Sheet.ActAsync(AdminIssueCommand.Reply, Reviewed(), "  Reply  ", recipient)).Accepted);
        Assert.Null(scope.SentTag);
        Assert.Equal("POST /api/v2/admin/issues/one/replies", scope.Kit.Http.Requests.First());
        using var payload = JsonDocument.Parse(scope.Kit.Http.Bodies.First()!);
        Assert.Equal("Reply", payload.RootElement.GetProperty("body").GetString());
        Assert.Equal(expected, payload.RootElement.TryGetProperty("report_id", out var report) ? report.GetString() : null);
        Assert.Equal(1, scope.Reads);
    }

    [Fact]
    public async Task ForwardAndDeleteUseTheirSpecificContracts()
    {
        using var scope = new Scope();
        scope.Serve(() => new(HttpStatusCode.Accepted));
        var forward = await scope.Sheet.ActAsync(AdminIssueCommand.Forward, Reviewed());
        Assert.True(forward.Accepted);
        Assert.Null(scope.SentTag);
        Assert.Equal("POST /api/v2/admin/issues/one/forward", scope.Kit.Http.Requests.First());
        scope.Serve(() => new(HttpStatusCode.NoContent));
        var delete = await scope.Sheet.ActAsync(AdminIssueCommand.Delete, Reviewed());
        Assert.True(delete.Accepted && delete.Deleted);
        Assert.Equal("\"opened\"", scope.SentTag);
        Assert.Equal(1, scope.Reads);
    }

    [Theory]
    [InlineData(AdminIssueCommand.Resolve, "open", 412)]
    [InlineData(AdminIssueCommand.Reopen, "resolved", 409)]
    [InlineData(AdminIssueCommand.Delete, "open", 428)]
    [InlineData(AdminIssueCommand.Dismiss, "open", 422)]
    [InlineData(AdminIssueCommand.Reply, "open", 429)]
    [InlineData(AdminIssueCommand.Forward, "open", 409)]
    [InlineData(AdminIssueCommand.Delete, "open", 403)]
    [InlineData(AdminIssueCommand.Reply, "open", 404)]
    public async Task RefusalsPreserveTheProblemAndRefreshDetailQueueAndCounts(AdminIssueCommand command, string status, int code)
    {
        using var scope = new Scope();
        scope.Serve(() =>
        {
            var response = AdminMonitorKit.Json("""{"detail":"Issue action refused."}""", (HttpStatusCode)code);
            response.Content.Headers.ContentType = new MediaTypeHeaderValue("application/problem+json");
            return response;
        });
        var refreshed = 0;
        var result = await scope.Sheet.ActAsync(command, Reviewed(status), "Checked",
            refreshSurfaces: () => { refreshed++; return Task.CompletedTask; });
        Assert.False(result.Accepted);
        Assert.Equal(code == 412, result.Conflict);
        Assert.Equal("Issue action refused.", result.Message);
        Assert.Equal("\"current\"", scope.Sheet.Detail?.ETag);
        Assert.Equal(1, refreshed);
        Assert.False(scope.Sheet.Busy);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(" ")]
    [InlineData("*")]
    public async Task InvalidValidatorsRefuseBeforeSending(string? validator)
    {
        using var scope = new Scope();
        scope.Serve(() => throw new InvalidOperationException("Unexpected write"));
        var result = await scope.Sheet.ActAsync(AdminIssueCommand.Delete, Reviewed(etag: validator));
        Assert.Equal("Reload this page before making changes.", result.Message);
        Assert.Equal(1, scope.Reads);
        Assert.StartsWith("GET ", Assert.Single(scope.Kit.Http.Requests));
    }

    [Fact]
    public async Task InvalidInputAndIneligibleForwardNeverSend()
    {
        using var scope = new Scope();
        var longText = new string('x', AdminIssueSheet.NoteLimit + 1);
        Assert.False((await scope.Sheet.ActAsync(AdminIssueCommand.Resolve, Reviewed(), longText)).Accepted);
        Assert.False((await scope.Sheet.ActAsync(AdminIssueCommand.Reply, Reviewed(), " ")).Accepted);
        Assert.False((await scope.Sheet.ActAsync(AdminIssueCommand.Reply, Reviewed(), longText)).Accepted);
        Assert.False((await scope.Sheet.ActAsync(AdminIssueCommand.Forward, Reviewed("resolved"))).Accepted);
        Assert.False((await scope.Sheet.ActAsync(AdminIssueCommand.Forward, Reviewed() with { Tracker = new() { State = "pending" } })).Accepted);
        Assert.Empty(scope.Kit.Http.Requests);
    }

    [Theory]
    [InlineData(AdminIssueCommand.Delete, "Couldn't delete the issue.")]
    [InlineData(AdminIssueCommand.Resolve, "Couldn't update the issue.")]
    public async Task UsesTheLocalizedFallbackAfterAnUnreadableSuccess(AdminIssueCommand command, string message)
    {
        using var scope = new Scope();
        scope.Serve(() => AdminMonitorKit.Json("{}", HttpStatusCode.Accepted));
        Assert.Equal(message, (await scope.Sheet.ActAsync(command, Reviewed())).Message);
        Assert.Equal(1, scope.Reads);
    }
}
