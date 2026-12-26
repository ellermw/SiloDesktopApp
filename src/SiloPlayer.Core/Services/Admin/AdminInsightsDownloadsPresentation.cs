using System.Globalization;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Admin;

namespace SiloPlayer.Core.Services.Admin;

/// <summary>The Downloads tab's own choice (official <c>DownloadsView</c>). It is not part of the location.</summary>
public enum AdminInsightsDownloadsView { All, Active, PlaybackSpeed }

/// <summary>
/// The pages of one Downloads read (official <c>useAdminInsightsDownloads</c>, 8007b626d): the first page and every page "Load more"
/// added, for one window, account and view. The next page is asked for with the cursor the last one gave.
/// <para>
/// One instance is the cached result of one reader key. Not thread-safe: call it from the UI thread; <see cref="LoadMoreAsync"/>
/// completes back on the caller's context.
/// </para>
/// </summary>
public sealed class AdminInsightsDownloadPages
{
    private readonly List<AdminMediaTransfer> _rows = [];
    private readonly HashSet<string> _ids = new(StringComparer.Ordinal);
    private readonly HashSet<string> _cursors = new(StringComparer.Ordinal);
    private readonly Func<string?, CancellationToken, Task<AdminMediaTransferPage>> _fetch;
    private string? _next;
    private Task<bool>? _loading;
    private CancellationToken _loadingToken;

    private AdminInsightsDownloadPages(Func<string?, CancellationToken, Task<AdminMediaTransferPage>> fetch) => _fetch = fetch;

    /// <summary>
    /// Reads the list from its first page, <paramref name="pages"/> pages deep (at least one, fewer when the list ends sooner). A re-read of
    /// a list the administrator had paged into reads it as deep again, so the rows on screen stay. One failed page fails the whole read.
    /// </summary>
    public static async Task<AdminInsightsDownloadPages> ReadAsync(
        Func<string?, CancellationToken, Task<AdminMediaTransferPage>> fetch, int pages, CancellationToken ct = default)
    {
        var result = new AdminInsightsDownloadPages(fetch);
        do result.Add(await fetch(result._next, ct));
        while (result.PageCount < pages && result.HasMore);
        return result;
    }

    /// <summary>Refresh the same key to its committed depth, including any page already being requested.</summary>
    public async Task<AdminInsightsDownloadPages> ReloadAsync(CancellationToken ct)
    {
        if (PendingMore is { } pending) await pending.WaitAsync(ct);
        ct.ThrowIfCancellationRequested();
        return await ReadAsync(_fetch, PageCount, ct);
    }

    /// <summary>Every loaded transfer once, in page order.</summary>
    public IReadOnlyList<AdminMediaTransfer> Rows => _rows;

    public int PageCount { get; private set; }

    public bool HasMore => _next != null;

    // A remounted tab can reuse this result before the previous tab's cancelled request has unwound.
    private Task<bool>? PendingMore => !_loadingToken.IsCancellationRequested && _loading is { IsCompleted: false } ? _loading : null;
    public bool IsLoadingMore => PendingMore != null;

    /// <summary>The last "Load more" failed; the list is as it was and Retry reads that page again.</summary>
    public Exception? MoreError { get; private set; }

    /// <summary>
    /// Reads the next page and adds it. True when a page was added; false when there is none, or the read failed (<see cref="MoreError"/>
    /// says why, unless the caller cancelled it). A second call while one is running awaits that one.
    /// </summary>
    public Task<bool> LoadMoreAsync(CancellationToken ct = default)
    {
        if (PendingMore is { } running) return running;
        if (_next is not { } cursor) return Task.FromResult(false);
        MoreError = null;
        _loadingToken = ct;
        return _loading = ReadMoreAsync(cursor, ct);
    }

    private async Task<bool> ReadMoreAsync(string cursor, CancellationToken ct)
    {
        try
        {
            var page = await _fetch(cursor, ct);
            if (ct.IsCancellationRequested) return false;
            Add(page);
            return true;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            if (!ct.IsCancellationRequested) MoreError = error;
            return false;
        }
    }

    private void Add(AdminMediaTransferPage page)
    {
        if (page.Items.Count > AdminInsightsApi.DownloadsPageSize)
            throw new AdminListInconsistentException(AdminListProblem.OversizedPage);
        string? next = null;
        if (page.Page is { HasMore: true } info)
        {
            next = info.NextCursor;
            if (string.IsNullOrWhiteSpace(next) || !AdminPaging.IsValidCursor(next))
                throw new AdminListInconsistentException(AdminListProblem.MissingContinuation);
            if (!page.Items.Exists(item => !_ids.Contains(item.Id)))
                throw new AdminListInconsistentException(AdminListProblem.InvalidPage);
            if (!_cursors.Add(next)) throw new AdminListInconsistentException(AdminListProblem.RepeatedContinuation);
        }
        else if (!string.IsNullOrEmpty(page.Page?.NextCursor))
            throw new AdminListInconsistentException(AdminListProblem.InvalidPage);
        foreach (var item in page.Items)
            if (_ids.Add(item.Id)) _rows.Add(item);
        PageCount++;
        _next = next;
    }
}

/// <summary>One row of the Downloads table as it reads. Two equal rows draw the same, so an equal one is left on screen as it is.</summary>
public sealed record AdminInsightsDownloadRow(
    string Id, string Started, bool Active, string Duration, string Title, string? Episode, string Kind, string Account, string? Address,
    string App, string? AppVersion, string? UserAgent, string Sent, string Requests, string Speed, bool AtPlaybackSpeed);

/// <summary>The Downloads tab (official <c>DownloadsTab.tsx</c>, 8007b626d) shaped from its transfers.</summary>
public static class AdminInsightsDownloadsPresentation
{
    private const string Prefix = "web.admin.insights.downloads.";

    public static IReadOnlyList<AdminInsightsDownloadsView> Views { get; } =
        [AdminInsightsDownloadsView.All, AdminInsightsDownloadsView.Active, AdminInsightsDownloadsView.PlaybackSpeed];

    private static string T(string key, params (string, object?)[] values) => AdminInsightsText.T(Prefix + key, values);

    public static string ViewLabel(AdminInsightsDownloadsView view) => T(view switch
    {
        AdminInsightsDownloadsView.Active => "view.active",
        AdminInsightsDownloadsView.PlaybackSpeed => "view.playbackSpeed",
        _ => "view.all",
    });

    /// <summary>A narrowed list (by the view or an account) says nothing matches rather than that there were no downloads.</summary>
    public static string EmptyText(AdminInsightsDownloadsView view, long? userId)
        => T(view != AdminInsightsDownloadsView.All || userId != null ? "emptyFiltered" : "empty");

    /// <summary>A kind this build does not know (added by a newer server) is another file request.</summary>
    public static string KindLabel(string kind) => T(kind switch
    {
        "direct_download" or "managed_download" or "jellyfin_download" or "proxy_download" => "kind." + kind,
        _ => "kind.otherRequest",
    });

    /// <summary>One decimal at most under 10 and none from 10; a dash when the server could not tell.</summary>
    public static string Speed(double? pace) => pace is not { } value
        ? DashboardFormat.Dash
        : T("pace", ("pace", value.ToString(value < 10 ? "#,0.#" : "#,0", CultureInfo.CurrentCulture)));

    /// <summary>The instant on the clock of the page's time zone; this machine's clock for a zone it does not know.</summary>
    public static DateTimeOffset InZone(DateTimeOffset instant, string tz)
    {
        try { return TimeZoneInfo.ConvertTime(instant, TimeZoneInfo.FindSystemTimeZoneById(tz)); }
        catch (Exception error) when (error is TimeZoneNotFoundException or InvalidTimeZoneException or ArgumentException)
        {
            return instant.ToLocalTime();
        }
    }

    /// <param name="tz">The page's time zone, in which start times are shown.</param>
    /// <param name="timestamp">Writes a date and time, with seconds, as the clock it is given reads; it must not move it to another zone.</param>
    public static IReadOnlyList<AdminInsightsDownloadRow> Rows(
        IEnumerable<AdminMediaTransfer> transfers, string tz, Func<DateTimeOffset, string> timestamp)
        => [.. transfers.Select(transfer => Row(transfer, tz, timestamp))];

    private static AdminInsightsDownloadRow Row(AdminMediaTransfer item, string tz, Func<DateTimeOffset, string> timestamp)
    {
        var started = AdminInsightsRules.TryParseInstant(item.StartedAt, out var start);
        double? seconds = started && AdminInsightsRules.TryParseInstant(item.LastByteAt, out var last) ? (last - start).TotalSeconds : null;
        var series = NonEmpty(item.SeriesTitle);
        var app = NonEmpty(item.ClientName);
        var sent = DashboardFormat.DataTotal(item.BytesSent);
        return new AdminInsightsDownloadRow(
            item.Id,
            started ? timestamp(InZone(start, tz)) : item.StartedAt,
            item.Active,
            AdminPlaybackHistoryPresentation.FormatDuration(seconds),
            series ?? NonEmpty(item.MediaTitle) ?? AdminInsightsText.T("web.common.activity.title.file", ("id", item.MediaFileId)),
            series != null ? NonEmpty(item.MediaTitle) : null,
            KindLabel(item.Kind),
            NonEmpty(item.Username) ?? DashboardFormat.Dash,
            NonEmpty(item.ClientIp),
            app ?? NonEmpty(item.UserAgent) ?? T("unknownApp"),
            app != null ? NonEmpty(item.ClientVersion) : null,
            app != null ? NonEmpty(item.UserAgent) : null,
            item.FileSize is > 0 ? T("sentOfSize", ("sent", sent), ("size", DashboardFormat.DataTotal(item.FileSize))) : sent,
            T("requests", AdminInsightsText.Count(item.RequestCount)),
            Speed(item.PlaybackPace),
            item.AtPlaybackSpeed);
    }

    private static string? NonEmpty(string? value) => string.IsNullOrEmpty(value) ? null : value;
}
