using System.Net;
using System.Text.Json;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Models.Admin;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Admin;
using static SiloPlayer.Core.Api.SiloApiClient;

namespace SiloPlayer.Core.Api;

/// <summary>Acting-admin issue, settings and tracker operations at official bc17dc056.</summary>
public sealed class AdminIssuesApi(SiloApiClient client)
{
    private const string Issues = "/api/v2/admin/issues";
    private const string Settings = "/api/v2/admin/issue-settings";
    private const string Trackers = "/api/v2/admin/issue-trackers";
    public const int QueuePageSize = 25;
    /// <summary>Invalidates viewer reporting status after the server accepts issue settings.</summary>
    public event Action? ReportingSettingsChanged;

    /// <summary>
    /// Official #5910: the card-size poster at an issue's <c>poster_url</c>, a signed path on this server. The bytes are read
    /// under the admin lease with the signed address and no extra credentials; an unusable poster is an exception the caller
    /// answers with its fallback tile.
    /// </summary>
    public Task<byte[]> PosterBytesAsync(MonitorAuthorityLease owner, string posterUrl, CancellationToken ct = default) =>
        client.AdminCollectionImageAsync(owner, posterUrl, ct);

    public async Task<AdminCursorPage<AdminIssue>> ListQueueAsync(MonitorAuthorityLease owner, AdminIssueFilter filter,
        string? cursor = null, CancellationToken ct = default)
    {
        var path = Issues + "?status=" + Uri.EscapeDataString(filter.Status);
        foreach (var (key, value) in new (string, string?)[]
        {
            ("category", filter.Category), ("q", filter.Search), ("content_id", filter.ContentId),
            ("user_id", filter.UserId), ("tracker_state", filter.TrackerState),
        })
            if (!string.IsNullOrEmpty(value)) path += "&" + key + "=" + Uri.EscapeDataString(value);
        var page = await SendAsync<ApiCollectionPage<AdminIssue>>(owner, HttpMethod.Get,
            AdminPaging.WithPage(path, QueuePageSize, cursor), ct).ConfigureAwait(false);
        var next = page.Page is { HasMore: true } info && AdminPaging.IsValidCursor(info.NextCursor) && info.NextCursor != cursor
            ? info.NextCursor : null;
        return new(page.Items, next);
    }

    public async Task<AdminIssueCounts> GetCountsAsync(MonitorAuthorityLease owner, CancellationToken ct = default)
    {
        var counts = await SendAsync<AdminIssueCounts>(owner, HttpMethod.Get, Issues + "/counts", ct).ConfigureAwait(false);
        if (counts.Open < 0 || counts.Resolved < 0 || counts.Dismissed < 0)
            throw new InvalidDataException("Invalid issue counts.");
        return counts;
    }

    public Task<AdminIssueDetail> GetIssueAsync(MonitorAuthorityLease owner, string id, CancellationToken ct = default) =>
        SendAsync<AdminIssueDetail>(owner, HttpMethod.Get, Resource(Issues, id), ct);

    public Task<AdminIssue> UpdateIssueAsync(MonitorAuthorityLease owner, string id, string? etag, AdminIssueUpdate body, CancellationToken ct = default) =>
        SendAsync<AdminIssue>(owner, HttpMethod.Patch, Resource(Issues, id), ct, AdminIssueBody(body), RequireETag(etag));

    public Task<AdminIssueActivity> ReplyAsync(MonitorAuthorityLease owner, string id, AdminIssueReply body, CancellationToken ct = default) =>
        SendAsync<AdminIssueActivity>(owner, HttpMethod.Post, Resource(Issues, id) + "/replies", ct, AdminIssueBody(body), expected: HttpStatusCode.Created);

    public Task DeleteIssueAsync(MonitorAuthorityLease owner, string id, string? etag, CancellationToken ct = default) =>
        SendAsync<bool>(owner, HttpMethod.Delete, Resource(Issues, id), ct, etag: RequireETag(etag), expected: HttpStatusCode.NoContent);

    public Task ForwardIssueAsync(MonitorAuthorityLease owner, string id, CancellationToken ct = default) =>
        SendAsync<bool>(owner, HttpMethod.Post, Resource(Issues, id) + "/forward", ct, expected: HttpStatusCode.Accepted);

    public Task<AdminIssueSettings> GetSettingsAsync(MonitorAuthorityLease owner, CancellationToken ct = default) =>
        SendAsync<AdminIssueSettings>(owner, HttpMethod.Get, Settings, ct);

    public async Task<AdminIssueSettings> UpdateSettingsAsync(MonitorAuthorityLease owner, string? etag, AdminIssueSettingsUpdate body, CancellationToken ct = default)
    {
        var saved = await SendAsync<AdminIssueSettings>(owner, HttpMethod.Patch, Settings, ct, AdminIssueBody(body), RequireETag(etag)).ConfigureAwait(false);
        foreach (var listener in ReportingSettingsChanged?.GetInvocationList() ?? [])
        {
            try { ((Action)listener)(); }
            catch (Exception) { } // Invalidation cannot turn a confirmed save into a refusal.
        }
        return saved;
    }

    public async Task<IReadOnlyList<AdminIssueTrackerKind>> ListAvailableTrackersAsync(MonitorAuthorityLease owner, CancellationToken ct = default) =>
        (await SendAsync<ApiCollectionPage<AdminIssueTrackerKind>>(owner, HttpMethod.Get, Trackers + "/available", ct).ConfigureAwait(false)).Items;

    public async Task<IReadOnlyList<AdminIssueTrackerConnection>> ListTrackerConnectionsAsync(MonitorAuthorityLease owner, CancellationToken ct = default) =>
        (await SendAsync<ApiCollectionPage<AdminIssueTrackerConnection>>(owner, HttpMethod.Get, Trackers, ct).ConfigureAwait(false)).Items;

    public Task<AdminIssueTrackerConnection> GetTrackerConnectionAsync(MonitorAuthorityLease owner, string id, CancellationToken ct = default) =>
        SendAsync<AdminIssueTrackerConnection>(owner, HttpMethod.Get, Resource(Trackers, id), ct);

    public Task<AdminIssueTrackerConnection> CreateTrackerConnectionAsync(MonitorAuthorityLease owner, AdminIssueTrackerConnectionCreate body, CancellationToken ct = default) =>
        SendAsync<AdminIssueTrackerConnection>(owner, HttpMethod.Post, Trackers, ct, AdminIssueBody(body), expected: HttpStatusCode.Created);

    public Task<AdminIssueTrackerConnection> UpdateTrackerConnectionAsync(MonitorAuthorityLease owner, string id, string? etag,
        AdminIssueTrackerConnectionWrite body, CancellationToken ct = default) =>
        SendAsync<AdminIssueTrackerConnection>(owner, HttpMethod.Patch, Resource(Trackers, id), ct, AdminIssueBody(body), RequireETag(etag));

    public Task DeleteTrackerConnectionAsync(MonitorAuthorityLease owner, string id, string? etag, CancellationToken ct = default) =>
        SendAsync<bool>(owner, HttpMethod.Delete, Resource(Trackers, id), ct, etag: RequireETag(etag), expected: HttpStatusCode.NoContent);

    public Task<AdminIssueTrackerTestResult> TestTrackerConnectionAsync(MonitorAuthorityLease owner, string id, CancellationToken ct = default) =>
        SendAsync<AdminIssueTrackerTestResult>(owner, HttpMethod.Post, Resource(Trackers, id) + "/test", ct);

    public static bool IsEditConflict(Exception error) => error is ApiException { StatusCode: 412 };

    public static IReadOnlyDictionary<string, string> IssueTrackerFieldErrors(Exception error)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (error is ApiException api)
            foreach (var field in api.FieldErrors)
                if (field.Location is { Length: > 5 } location && location.StartsWith("body.", StringComparison.Ordinal))
                    result.TryAdd(location[5..], ApiProblemText.FieldDetail(field));
        return result;
    }

    public static string? IssueTrackerFormError(Exception error) =>
        (error as ApiException)?.FieldErrors.FirstOrDefault(field => field.Location == "body")?.Detail;

    private Task<T> SendAsync<T>(MonitorAuthorityLease owner, HttpMethod method, string path, CancellationToken ct,
        JsonElement? body = null, string? etag = null, HttpStatusCode expected = HttpStatusCode.OK) =>
        client.AdminIssueSendAsync<T>(owner, method, path, expected, body, etag, ct);

    private static string Resource(string path, string id)
    {
        if (string.IsNullOrWhiteSpace(id) || id is "." or "..") throw new ArgumentException("Invalid issue administration ID.", nameof(id));
        return path + "/" + Uri.EscapeDataString(id);
    }

    private static string RequireETag(string? etag) =>
        string.IsNullOrWhiteSpace(etag) || etag.Trim() == "*"
            ? throw new InvalidOperationException(AdminIssuesText.T("web.admin.issues.errors.reloadFirst"))
            : etag;
}
