using System.Net;
using System.Net.Http.Headers;
using System.Text;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Localization;

namespace SiloPlayer.Tests;

/// <summary>
/// Hand-written fixtures for the viewer issues API (official #5579, openapi.json at bc17dc056, §2.1 of the
/// nov30 triage). Upstream ships no issue fixtures, so these follow the schema field by field.
/// </summary>
internal static class IssueFixtures
{
    public const string StatusAvailable = """
        {"allowed":true,"categories":["video","audio","subtitles","metadata","version","other"],"comments_supported":true,
         "revision":"rev-1","shared_with_tracker":true,"state":"available"}
        """;

    /// <summary>A server with the tracker comment relay (official #5828): the new status members are present.</summary>
    public const string StatusSharedComments = """
        {"allowed":true,"categories":["video","audio","subtitles","metadata","version","other"],"comments_supported":true,
         "revision":"rev-3","shared_with_tracker":true,"tracker_categories":["video","audio"],"comments_shared_with_tracker":true,"state":"available"}
        """;

    public const string StatusNotAllowed = """
        {"allowed":false,"categories":["video","audio","subtitles","metadata","version","other"],"comments_supported":true,
         "revision":"rev-2","shared_with_tracker":false,"state":"available"}
        """;

    public const string StatusNotConfigured = """
        {"allowed":false,"categories":[],"comments_supported":false,"revision":"rev-0","shared_with_tracker":false,"state":"not_configured"}
        """;

    public const string EpisodeReport = """
        {"id":"rep-1","issue_id":"iss-9","status":"open","category":"subtitles","receipt":false,
         "target":{"kind":"episode","content_id":"ep-3","series_id":"ser-1","season_number":1,"episode_number":3,
                   "title":"Severance","episode_title":"In Perpetuity","year":2022},
         "version":{"file_id":"f-77","label":"Director's Cut · 2160p HDR · HEVC","hdr":true,"resolution":"2160p",
                    "video_codec":"hevc","edition":"Director's Cut","edition_key":"directors-cut","part_index":1,"part_total":2},
         "description":"Subtitles drift after the opening.","position_ms":754000,"resolution_note":"",
         "playback_attached":true,"created_at":"2026-11-29T10:00:00Z","updated_at":"2026-11-29T11:30:00Z","resolved_at":null,
         "activity":[
           {"id":"a-1","kind":"status","author":"you","body":"","status_to":"open","created_at":"2026-11-29T10:00:00Z"},
           {"id":"a-2","kind":"comment","author":"admin","author_name":"Mark","body":"Looking into it.","created_at":"2026-11-29T11:30:00Z"},
           {"id":"a-3","kind":"status","author":"system","body":"","status_from":"open","status_to":"resolved","created_at":"2026-11-29T12:00:00Z"}
         ]}
        """;

    /// <summary>The episode report on a server that shares its comments with the tracker (official #5828).</summary>
    public static readonly string EpisodeReportSharedComments = EpisodeReport.Replace("\"playback_attached\":true,", "\"playback_attached\":true,\"comments_shared_with_tracker\":true,");

    public const string ResolvedMovieReport = """
        {"id":"rep-2","issue_id":"iss-4","status":"resolved","category":"video","receipt":false,
         "target":{"kind":"movie","content_id":"mov-1917","title":"1917","year":2019},"version":null,
         "description":"","resolution_note":"Replaced the file.","playback_attached":false,
         "created_at":"2026-11-20T08:00:00Z","updated_at":"2026-11-21T09:00:00Z","resolved_at":"2026-11-21T09:00:00Z"}
        """;

    /// <summary>A receipt: the viewer can no longer open the title, so target details, version, description and activity are left out.</summary>
    public const string ReceiptReport = """
        {"id":"rep-3","issue_id":"iss-5","status":"dismissed","category":"lighting","receipt":true,
         "target":{"kind":"movie","content_id":""},"version":null,"description":"","playback_attached":false,
         "created_at":"2026-11-18T08:00:00Z","updated_at":"2026-11-19T08:00:00Z","resolved_at":"2026-11-19T08:00:00Z"}
        """;

    public const string CommentEntry = """
        {"id":"a-9","kind":"comment","author":"you","body":"Still happens.","created_at":"2026-11-30T09:00:00Z"}
        """;

    public static string Page(bool hasMore, string? nextCursor, params string[] reports)
        => "{\"items\":[" + string.Join(",", reports) + "],\"page\":{\"has_more\":" + (hasMore ? "true" : "false")
           + (nextCursor == null ? "" : ",\"next_cursor\":\"" + nextCursor + "\"") + "}}";

    public static string Problem(string type, int status, string? detail = null, string? title = null)
        => "{\"type\":\"https://silo.invalid/docs/api/v2/problems/" + type + "\",\"status\":" + status
           + (title == null ? "" : ",\"title\":\"" + title + "\"") + (detail == null ? "" : ",\"detail\":\"" + detail + "\"") + "}";
}

internal sealed record IssueCall(HttpMethod Method, string PathAndQuery, string? IfNoneMatch, string? ProfileId, string? Body, bool HadContent);

/// <summary>Records every request and answers through <see cref="Respond"/> (default: 200 with an empty object).</summary>
internal sealed class IssueWire : HttpMessageHandler
{
    private readonly object _gate = new();
    private readonly List<IssueCall> _calls = [];
    public Func<HttpRequestMessage, Task<HttpResponseMessage>>? RespondAsync { get; set; }
    public Func<HttpRequestMessage, HttpResponseMessage> Respond { get; set; } = _ => Json("{}");

    public IReadOnlyList<IssueCall> Calls { get { lock (_gate) return [.. _calls]; } }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content == null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
        var call = new IssueCall(request.Method, request.RequestUri!.PathAndQuery,
            request.Headers.TryGetValues("If-None-Match", out var etags) ? etags.Single() : null,
            request.Headers.TryGetValues("X-Profile-Id", out var profiles) ? profiles.Single() : null,
            string.IsNullOrEmpty(body) ? null : body, request.Content != null);
        lock (_gate) _calls.Add(call);
        return RespondAsync != null ? await RespondAsync(request) : Respond(request);
    }

    public static HttpResponseMessage Json(string json, HttpStatusCode status = HttpStatusCode.OK, string? etag = null)
    {
        var response = new HttpResponseMessage(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        if (etag != null) response.Headers.ETag = EntityTagHeaderValue.Parse(etag);
        return response;
    }

    public static HttpResponseMessage Problem(HttpStatusCode status, string type, string? detail = null, TimeSpan? retryAfter = null, string? title = null)
    {
        var response = new HttpResponseMessage(status)
        {
            Content = new StringContent(IssueFixtures.Problem(type, (int)status, detail, title), Encoding.UTF8, "application/problem+json"),
        };
        if (retryAfter is { } delay) response.Headers.RetryAfter = new RetryConditionHeaderValue(delay);
        return response;
    }

    public static HttpResponseMessage NotModified(string etag)
    {
        var response = new HttpResponseMessage(HttpStatusCode.NotModified);
        response.Headers.ETag = EntityTagHeaderValue.Parse(etag);
        return response;
    }
}

internal sealed class IssueHarness : IDisposable
{
    public IssueWire Wire { get; } = new();
    public HttpClient Http { get; }
    public SiloApiClient Client { get; }
    public IssuesApi Api { get; }

    public IssueHarness(string profile = "profile-a")
    {
        Http = new HttpClient(Wire);
        Client = new SiloApiClient(Http);
        Client.SetBaseUrl("https://issues.invalid");
        Client.SetProfile(profile);
        Api = new IssuesApi(Client);
    }

    public void Dispose()
    {
        Http.Dispose();
        Wire.Dispose();
    }
}

internal sealed class IssueClock : TimeProvider
{
    private long _ticks;
    public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    public override long GetTimestamp() => Interlocked.Read(ref _ticks);
    public void Advance(TimeSpan by) => Interlocked.Add(ref _ticks, by.Ticks);
}

internal static class IssueLocales
{
    public static readonly AppLocale English = new LocaleService().Create(AppLocaleResolution.Resolve("en", [], "en-US"));
}
