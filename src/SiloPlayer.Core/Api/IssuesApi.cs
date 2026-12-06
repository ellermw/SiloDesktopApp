using System.Text.Json;
using SiloPlayer.Core.Models.Issues;

namespace SiloPlayer.Core.Api;

/// <summary>The ways a report create can be refused that the report dialog explains itself.</summary>
public enum IssueCreateRefusal
{
    /// <summary>404: the title or version is gone, or the server has no issues API.</summary>
    Unavailable,
    /// <summary>Problem type <c>capability_disabled</c>: reporting is off on this server.</summary>
    Disabled,
    /// <summary>429 without <c>Retry-After</c>: the open-report limit, which clears only as issues are resolved.</summary>
    Quota,
    /// <summary>429 with <c>Retry-After</c>: the daily limit or request throttling, which clears with time.</summary>
    Later,
}

/// <summary>A change to the viewer's reports: lists should be read again, and the named report too unless it was removed.</summary>
public sealed record IssueReportsChange(string? ReportId, IssueReport? Report, bool Removed);

/// <summary>
/// The viewer's issue reports (official #5579; WebUI <c>web/src/api/v2/issues.ts</c>): the capability, the
/// profile's own reports and their actions. Profile-scoped: the client sends <c>X-Profile-Id</c> (and the PIN
/// grant) on every call. Reads fail with <see cref="OperationCanceledException"/> when the account or profile
/// changed while they were in flight; writes are bound to the account and profile that started them.
/// </summary>
public class IssuesApi(SiloApiClient client)
{
    /// <summary>Categories in the server's display order.</summary>
    public static readonly IReadOnlyList<string> Categories = ["video", "audio", "subtitles", "metadata", "version", "other"];

    /// <summary>Longest description or comment a report may carry.</summary>
    public const int DescriptionMax = 2000;

    /// <summary>Rows per page of the viewer's list; the server answers at most 50.</summary>
    public const int PageSize = 25;

    /// <summary>
    /// Raised after a write: on success for a create, and whether it succeeded or not for an action on a report,
    /// because an administrator may have acted first (WebUI <c>onSettled</c>). Raised on the thread the answer
    /// arrives on; handlers marshal to their dispatcher.
    /// </summary>
    public event Action<IssueReportsChange>? ReportsChanged;

    private long _reportsRevision;

    /// <summary>
    /// Grows with every write <see cref="ReportsChanged"/> reports, so a list that was not listening (a retained page that
    /// is off screen) can tell that it is stale.
    /// </summary>
    public long ReportsRevision => Interlocked.Read(ref _reportsRevision);

    private void Publish(IssueReportsChange change)
    {
        Interlocked.Increment(ref _reportsRevision);
        ReportsChanged?.Invoke(change);
    }

    /// <summary>A category this client knows, or <c>other</c>.</summary>
    public static string KnownCategory(string? category) =>
        category != null && Categories.Contains(category) ? category : "other";

    /// <summary>A fresh <c>submission_id</c>. Keep it for every retry of the same report.</summary>
    public static string NewSubmissionId() => Guid.NewGuid().ToString();

    public ApiRequestContext CaptureContext() => client.CaptureContext();
    public ApiIdentityContext CaptureIdentityContext() => client.CaptureIdentityContext();
    public bool IsCurrentIdentityContext(ApiIdentityContext owner) => client.IsCurrentIdentityContext(owner);

    /// <summary>
    /// <c>GET /api/v2/issues/status</c> under <paramref name="context"/>, conditional on <paramref name="ifNoneMatch"/>.
    /// A server without the issues API (404, 405 or 501) answers as reporting off
    /// (<see cref="IssueFeatureStatus.Unsupported"/>), not as an error. Any other failure throws.
    /// </summary>
    public async Task<ConditionalRead<IssueFeatureStatus>> GetStatusAsync(ApiRequestContext context, string? ifNoneMatch = null,
        CancellationToken ct = default)
    {
        try
        {
            var read = await client.GetConditionalAsync<IssueFeatureStatus>(context, "/api/v2/issues/status", ifNoneMatch, ct).ConfigureAwait(false);
            if (read.Value is { } value) value.Categories ??= [];
            return read;
        }
        catch (ApiException error) when (error.StatusCode is 404 or 405 or 501)
        {
            if (!client.IsCurrentContext(context)) throw new OperationCanceledException("API context changed.", ct);
            return new(false, IssueFeatureStatus.NotSupportedByServer(), null);
        }
    }

    /// <summary>
    /// <c>GET /api/v2/issues</c>: one page of the viewer's reports, newest first. <paramref name="status"/> is
    /// <c>open</c>, <c>resolved</c> or <c>dismissed</c> (null or <c>all</c> for every status); <paramref name="contentId"/>
    /// matches a title and, for a series, its seasons and episodes.
    /// </summary>
    public async Task<IssueReportPage> ListAsync(string? status = null, string? contentId = null, string? cursor = null,
        CancellationToken ct = default)
    {
        var query = new List<string>();
        if (!string.IsNullOrWhiteSpace(status) && status != "all") query.Add($"status={Uri.EscapeDataString(status)}");
        if (!string.IsNullOrWhiteSpace(contentId)) query.Add($"content_id={Uri.EscapeDataString(contentId)}");
        if (!string.IsNullOrEmpty(cursor)) query.Add($"cursor={Uri.EscapeDataString(cursor)}");
        query.Add($"limit={PageSize}");
        var page = await ReadAsync<ApiCollectionPage<IssueReport>>("/api/v2/issues?" + string.Join("&", query), ct).ConfigureAwait(false);
        return new(page.Items ?? [], page.Page is { HasMore: true, NextCursor: { Length: > 0 } next } ? next : null);
    }

    /// <summary>
    /// The cursor of the page after <paramref name="last"/>, or null at the end. A cursor the list already
    /// visited would loop, so paging stops there (WebUI <c>getNextPageParam</c>).
    /// </summary>
    public static string? NextPageCursor(IssueReportPage last, IEnumerable<string> visitedCursors) =>
        last.NextCursor is { } next && !visitedCursors.Contains(next, StringComparer.Ordinal) ? next : null;

    /// <summary><c>GET /api/v2/issues/{id}</c>: one report with its timeline.</summary>
    public Task<IssueReport> GetAsync(string id, CancellationToken ct = default)
        => ReadAsync<IssueReport>(ReportPath(id), ct);

    /// <summary>
    /// <c>POST /api/v2/issues</c>. Sending the same <see cref="IssueReportCreateBody.SubmissionId"/> again answers
    /// with the report the first try made, so a retry after a lost answer is safe.
    /// </summary>
    public async Task<IssueReport> CreateAsync(IssueReportCreateBody body, ApiIdentityContext? owner = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(body);
        if (string.IsNullOrWhiteSpace(body.SubmissionId)) throw new ArgumentException("A submission id is required.", nameof(body));
        var report = await client.SendIdentityBoundRequestAsync<IssueReport>(owner ?? CaptureIdentityContext(), HttpMethod.Post,
            "/api/v2/issues", JsonSerializer.SerializeToElement(body, V2Json.Options), ct).ConfigureAwait(false);
        Publish(new(report.Id, report, false));
        return report;
    }

    /// <summary><c>POST /api/v2/issues/{id}/comments</c>. The answer is the new entry; read the report again for its timeline.</summary>
    public Task<IssueActivityEntry> CommentAsync(string id, string body, ApiIdentityContext? owner = null, CancellationToken ct = default, bool trackerDisclosureShown = false)
        => ActAsync(id, null, () => client.SendIdentityBoundRequestAsync<IssueActivityEntry>(owner ?? CaptureIdentityContext(),
            HttpMethod.Post, ReportPath(id) + "/comments", CommentBody(body, trackerDisclosureShown), ct));

    /// <summary>
    /// The comment body. <c>tracker_disclosure_shown</c> (official #5828) is sent only with <c>true</c>, which the caller gives only when the
    /// report says its comments are shared with the tracker: a server without the member refuses an unknown one with 422.
    /// </summary>
    private static Dictionary<string, object?> CommentBody(string body, bool trackerDisclosureShown)
    {
        var content = new Dictionary<string, object?> { ["body"] = body };
        if (trackerDisclosureShown) content["tracker_disclosure_shown"] = true;
        return content;
    }

    /// <summary><c>POST /api/v2/issues/{id}/resolve</c> ("It's fixed for me"): the answer reads the same whether it resolved or left a note.</summary>
    public Task<IssueReport> ResolveAsync(string id, ApiIdentityContext? owner = null, CancellationToken ct = default)
        => ActAsync(id, report => report, () => client.SendIdentityBoundRequestAsync<IssueReport>(owner ?? CaptureIdentityContext(),
            HttpMethod.Post, ReportPath(id) + "/resolve", null, ct));

    /// <summary><c>POST /api/v2/issues/{id}/reopen</c>. A 409 means another open report already covers it (<see cref="IsReopenConflict"/>).</summary>
    public Task<IssueReport> ReopenAsync(string id, ApiIdentityContext? owner = null, CancellationToken ct = default)
        => ActAsync(id, report => report, () => client.SendIdentityBoundRequestAsync<IssueReport>(owner ?? CaptureIdentityContext(),
            HttpMethod.Post, ReportPath(id) + "/reopen", null, ct));

    /// <summary><c>DELETE /api/v2/issues/{id}</c>: withdraws the report (204).</summary>
    public async Task WithdrawAsync(string id, ApiIdentityContext? owner = null, CancellationToken ct = default)
    {
        var removed = false;
        try
        {
            await client.SendIdentityBoundNoContentAsync(owner ?? CaptureIdentityContext(), HttpMethod.Delete, ReportPath(id), null, ct).ConfigureAwait(false);
            removed = true;
        }
        finally { Publish(new(id, null, removed)); }
    }

    /// <summary>WebUI <c>issueCreateRefusal</c>: the refusals the report dialog explains itself, or null for any other failure.</summary>
    public static IssueCreateRefusal? CreateRefusal(Exception error)
    {
        if (error is not ApiException api) return null;
        if (api.StatusCode == 404) return IssueCreateRefusal.Unavailable;
        if (api.ProblemType == "capability_disabled") return IssueCreateRefusal.Disabled;
        if (api.StatusCode == 429) return api.RetryAfterSeconds != null ? IssueCreateRefusal.Later : IssueCreateRefusal.Quota;
        return null;
    }

    /// <summary>WebUI <c>isIssueReopenConflict</c>: a reopen another open report already covers.</summary>
    public static bool IsReopenConflict(Exception error) => error is ApiException { StatusCode: 409 };

    /// <summary>A report that does not exist, or not for this profile.</summary>
    public static bool IsNotFound(Exception error) => error is ApiException { StatusCode: 404 };

    private static string ReportPath(string id) => $"/api/v2/issues/{Uri.EscapeDataString(id)}";

    private async Task<T> ReadAsync<T>(string path, CancellationToken ct)
    {
        var owner = CaptureIdentityContext();
        var value = await client.GetAsync<T>(path, ct).ConfigureAwait(false);
        if (!IsCurrentIdentityContext(owner)) throw new OperationCanceledException("Issue viewer changed.", ct);
        return value;
    }

    private async Task<T> ActAsync<T>(string id, Func<T, IssueReport>? report, Func<Task<T>> send)
    {
        IssueReport? answer = null;
        try
        {
            var result = await send().ConfigureAwait(false);
            answer = report?.Invoke(result);
            return result;
        }
        finally { Publish(new(id, answer, false)); }
    }
}
