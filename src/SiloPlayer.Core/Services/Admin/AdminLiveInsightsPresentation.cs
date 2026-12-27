using System.Runtime.ExceptionServices;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Models.Admin;

namespace SiloPlayer.Core.Services.Admin;

/// <summary>
/// One Insights › Live read (official <c>LiveTvTab.tsx</c>): the period's totals and the pages of ended sessions, the first and every page
/// "Show more" added. A session list that cannot be read does not take the totals with it: <see cref="HistoryError"/> says why and reading
/// again asks for the same page.
/// <para>
/// One instance is the cached result of one reader key. Not thread-safe: call it from the UI thread; <see cref="LoadMoreAsync"/> completes
/// back on the caller's context.
/// </para>
/// </summary>
public sealed class AdminLiveInsightsReport
{
    private readonly List<AdminLiveHistoryEntry> _rows = [];
    private readonly HashSet<string> _ids = new(StringComparer.Ordinal);
    private readonly HashSet<string> _cursors = new(StringComparer.Ordinal);
    private readonly Func<CancellationToken, Task<AdminLiveInsights>> _totals;
    private readonly Func<string?, CancellationToken, Task<AdminLiveHistoryPage>> _history;
    private string? _next;
    private Task<bool>? _loading;
    private CancellationToken _loadingToken;

    private AdminLiveInsightsReport(Func<CancellationToken, Task<AdminLiveInsights>> totals,
        Func<string?, CancellationToken, Task<AdminLiveHistoryPage>> history)
    {
        _totals = totals;
        _history = history;
    }

    public AdminLiveInsights Totals { get; private set; } = new();

    /// <summary>Every loaded session once, newest first.</summary>
    public IReadOnlyList<AdminLiveHistoryEntry> Rows => _rows;

    public int PageCount { get; private set; }

    public bool HasMore => _next != null;

    /// <summary>The last read of a page failed; the sessions shown stay as they were.</summary>
    public Exception? HistoryError { get; private set; }

    // A remounted tab can reuse this result before the previous tab's cancelled request has unwound.
    private Task<bool>? PendingMore => !_loadingToken.IsCancellationRequested && _loading is { IsCompleted: false } ? _loading : null;
    public bool IsLoadingMore => PendingMore != null;

    /// <summary>The totals and <paramref name="pages"/> pages of sessions, read side by side. Totals that fail fail the read.</summary>
    public static async Task<AdminLiveInsightsReport> ReadAsync(Func<CancellationToken, Task<AdminLiveInsights>> totals,
        Func<string?, CancellationToken, Task<AdminLiveHistoryPage>> history, int pages = 1, CancellationToken ct = default)
    {
        var result = new AdminLiveInsightsReport(totals, history);
        using var read = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var list = result.ReadPagesAsync(pages, read.Token);
        try
        {
            result.Totals = await totals(read.Token);
        }
        catch
        {
            // The report cannot be published. Stop and join the history walk before releasing the read.
            read.Cancel();
            await list;
            throw;
        }
        await list;
        ct.ThrowIfCancellationRequested();
        return result;
    }

    private async Task ReadPagesAsync(int pages, CancellationToken ct)
    {
        do
        {
            if (!await LoadMoreAsync(ct)) return;
        }
        while (PageCount < pages && HasMore);
    }

    /// <summary>
    /// A Refresh of the same window, as deep as the sessions on screen. When the list on screen cannot be read again it fails as a whole, so
    /// the caller keeps this result and says so.
    /// </summary>
    public async Task<AdminLiveInsightsReport> ReloadAsync(CancellationToken ct)
    {
        if (PendingMore is { } pending) await pending.WaitAsync(ct);
        ct.ThrowIfCancellationRequested();
        var again = await ReadAsync(_totals, _history, Math.Max(1, PageCount), ct);
        if (PageCount > 0 && again.HistoryError is { } error) ExceptionDispatchInfo.Throw(error);
        return again;
    }

    /// <summary>
    /// Reads the next page and adds it, or the first one when none has been read. True when a page was added; false when there is none, or
    /// the read failed (<see cref="HistoryError"/> says why, unless the caller cancelled it). A second call while one is running awaits that one.
    /// </summary>
    public Task<bool> LoadMoreAsync(CancellationToken ct = default)
    {
        if (PendingMore is { } running) return running;
        if (PageCount > 0 && _next == null) return Task.FromResult(false);
        _loadingToken = ct;
        return _loading = ReadPageAsync(_next, ct);
    }

    private async Task<bool> ReadPageAsync(string? cursor, CancellationToken ct)
    {
        try
        {
            ct.ThrowIfCancellationRequested();
            var page = await _history(cursor, ct);
            if (ct.IsCancellationRequested) return false;
            Add(page);
            HistoryError = null;
            return true;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            if (!ct.IsCancellationRequested) HistoryError = error;
            return false;
        }
    }

    private void Add(AdminLiveHistoryPage page)
    {
        if (page.Items.Count > AdminLiveInsightsApi.HistoryPageSize)
            throw new AdminListInconsistentException(AdminListProblem.OversizedPage);
        if (page.Items.Exists(item => string.IsNullOrWhiteSpace(item?.SessionId)))
            throw new AdminListInconsistentException(AdminListProblem.MissingIdentity);
        string? next = null;
        if (page.Page is { HasMore: true } info)
        {
            next = info.NextCursor;
            if (string.IsNullOrWhiteSpace(next) || !AdminPaging.IsValidCursor(next))
                throw new AdminListInconsistentException(AdminListProblem.MissingContinuation);
            if (!page.Items.Exists(item => !_ids.Contains(item.SessionId)))
                throw new AdminListInconsistentException(AdminListProblem.InvalidPage);
            if (!_cursors.Add(next)) throw new AdminListInconsistentException(AdminListProblem.RepeatedContinuation);
        }
        else if (!string.IsNullOrEmpty(page.Page?.NextCursor))
            throw new AdminListInconsistentException(AdminListProblem.InvalidPage);
        foreach (var item in page.Items)
            if (_ids.Add(item.SessionId)) _rows.Add(item);
        _next = next;
        PageCount++;
    }
}

/// <summary>One row of the sessions table as it reads. Two equal rows draw the same.</summary>
/// <param name="Initials">The channel's initials for its tile; null when the history kept no name.</param>
/// <param name="Why">The reasons the stream was changed, and why it failed, one per line.</param>
public sealed record AdminLiveHistoryRow(string Id, string Started, string Channel, string? Initials, string Programs, string Profile,
    string? Client, string Watched, string? Method, bool Failed, string Why);

/// <summary>Insights › Live (official <c>LiveTvTab.tsx</c>) shaped from its reads.</summary>
public static class AdminLiveInsightsPresentation
{
    private static string T(string key) => AdminLiveInsightsText.T("web.admin.insights.liveTv." + key);

    public static IReadOnlyList<AdminInsightsKpi> Kpis(AdminLiveInsights data) =>
    [
        new(T("kpi.sessions"), AdminInsightsNumbers.Count(data.Sessions)),
        new(AdminInsightsText.T("web.admin.insights.activity.kpi.watchTime"), WatchTime(data.WatchedSeconds)),
        new(T("kpi.viewers"), AdminInsightsNumbers.Count(data.Viewers), Accent: ActivityTone.Info),
        new(T("kpi.failed"), AdminInsightsNumbers.Count(data.Failed), Accent: data.Failed > 0 ? ActivityTone.Warning : null),
    ];

    public static string WatchTime(double seconds) =>
        DashboardFormat.WatchTime(seconds > 0 ? Math.Max(1, (long)Math.Round(seconds, MidpointRounding.AwayFromZero)) : 0);

    /// <summary>"101 News One", or the words for a channel the history no longer names.</summary>
    public static string ChannelLabel(string? number, string? name)
    {
        var label = string.Join(" ", new[] { number, name }.Where(part => !string.IsNullOrEmpty(part)));
        return label.Length > 0 ? label : AdminLiveInsightsText.T("web.admin.tv.live.streams.unknownChannel");
    }

    public static IReadOnlyList<AdminInsightsBarRow> TopChannels(AdminLiveInsights data) =>
        [.. data.TopChannels.Select(channel => new AdminInsightsBarRow(channel.ChannelId, ChannelLabel(channel.ChannelNumber, channel.ChannelName),
            channel.WatchedSeconds, AdminInsightsRules.SessionCount(channel.Sessions)))];

    public static IReadOnlyList<AdminInsightsBarRow> PlayMethods(AdminLiveInsights data) =>
        Counts(data.PlayMethods, (code, _) => AdminLiveInsightsText.MethodText(code));

    public static string PlayMethodsEmptyText(long sessions) => T(sessions == 0 ? "empty" : "noMethods");

    public static IReadOnlyList<AdminInsightsBarRow> Reasons(AdminLiveInsights data) =>
        Counts(data.TranscodeReasons, AdminLiveInsightsText.ReasonLabel);

    public static IReadOnlyList<AdminInsightsBarRow> Failures(AdminLiveInsights data) =>
        Counts(data.Failures, (code, _) => AdminLiveInsightsText.FailureText(code));

    private static IReadOnlyList<AdminInsightsBarRow> Counts(IEnumerable<AdminLiveCount> items, Func<string, string?, string> label) =>
        [.. items.Select(item => new AdminInsightsBarRow(string.IsNullOrEmpty(item.Value) ? item.Code : item.Code + "=" + item.Value,
            label(item.Code, item.Value), item.Count))];

    /// <param name="timestamp">Writes a date and time, with seconds, on this machine's clock.</param>
    public static IReadOnlyList<AdminLiveHistoryRow> Rows(IEnumerable<AdminLiveHistoryEntry> entries, Func<DateTimeOffset, string> timestamp)
        => [.. entries.Select(entry => Row(entry, timestamp))];

    private static AdminLiveHistoryRow Row(AdminLiveHistoryEntry entry, Func<DateTimeOffset, string> timestamp)
    {
        var failed = entry.Outcome == "failed";
        var programs = AppStrings.JoinList([.. entry.Programs.Select(program => program.Title).Where(title => !string.IsNullOrEmpty(title))]);
        // Why it was changed, and why it failed when it did: a session that played and then failed says both.
        var why = entry.Reasons.Select(reason => AdminLiveInsightsText.ReasonText(reason.Code, reason.Value)).ToList();
        if (failed) why.Add(AdminLiveInsightsText.FailureText(string.IsNullOrEmpty(entry.Refusal) ? entry.EndReason : entry.Refusal));
        return new AdminLiveHistoryRow(
            entry.SessionId,
            AdminInsightsRules.TryParseInstant(entry.StartedAt, out var started) ? timestamp(started) : entry.StartedAt,
            ChannelLabel(entry.ChannelNumber, entry.ChannelName),
            string.IsNullOrEmpty(entry.ChannelName) ? null : SiloPlayer.Core.Services.LiveTv.ChannelTile.Monogram(entry.ChannelName),
            programs.Length > 0 ? programs : AdminLiveInsightsText.T("web.admin.tv.live.activity.noProgram"),
            entry.ProfileName,
            string.IsNullOrEmpty(entry.ClientName) ? null : entry.ClientName,
            AdminPlaybackHistoryPresentation.FormatDuration(entry.WatchedSeconds),
            string.IsNullOrEmpty(entry.PlayMethod) ? null : AdminLiveInsightsText.MethodText(entry.PlayMethod),
            failed,
            string.Join("\n", why));
    }
}
