using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Issues;

namespace SiloPlayer.ViewModels;

/// <summary>
/// The viewer's issue reports (WebUI <c>pages/Issues.tsx</c> and <c>useMyIssueReports</c> at bc17dc056): newest first,
/// 25 a page, filtered by status, paged until the server has no more or a cursor repeats. A list is fresh for 30 seconds;
/// a write to the viewer's reports makes it stale. A failed read is retried once, except a 404, 401, 403 or timeout
/// (the WebUI's query defaults). Free of WinUI so its rules are unit tested; call it from one thread.
/// </summary>
public sealed partial class IssuesListViewModel : ObservableObject
{
    /// <summary>The status filters in the WebUI's order; <c>all</c> sends none.</summary>
    public static readonly IReadOnlyList<string> Filters = ["all", IssueReport.Open, IssueReport.Resolved, IssueReport.Dismissed];

    private static readonly TimeSpan StaleAfter = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(1);

    private readonly IssuesApi _api;
    private readonly TimeProvider _clock;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private readonly List<string> _visited = [];
    private string? _nextCursor;
    private long _generation;
    private ApiIdentityContext? _owner;
    private string? _loadedFilter;
    private long _loadedAt;
    private bool _stale = true;
    private long _loadedRevision = -1;
    private CancellationTokenSource? _load;

    public IssuesListViewModel(IssuesApi api, TimeProvider? clock = null, Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        _api = api;
        _clock = clock ?? TimeProvider.System;
        _delay = delay ?? Task.Delay;
    }

    public ObservableCollection<IssueReport> Rows { get; } = [];

    /// <summary>The selected status filter: <c>all</c>, <c>open</c>, <c>resolved</c> or <c>dismissed</c>.</summary>
    [ObservableProperty] private string _filter = "all";
    /// <summary>The first page is being read and no rows are shown (skeleton rows).</summary>
    [ObservableProperty] private bool _isLoading;
    /// <summary>The list could not be read and has no rows (the load error and Try again).</summary>
    [ObservableProperty] private bool _loadFailed;
    /// <summary>The server has another page (Load more).</summary>
    [ObservableProperty] private bool _hasMore;
    /// <summary>The next page is being read (Load more reads "Loading…" and is disabled).</summary>
    [ObservableProperty] private bool _isLoadingMore;

    /// <summary>The read failed because reporting is off (409 <c>capability_disabled</c>): the page should read the status again.</summary>
    public event Action? ReportingRefused;

    /// <summary>Nothing to list under the filter (WebUI's empty card).</summary>
    public bool IsEmpty => !IsLoading && !LoadFailed && Rows.Count == 0;

    /// <summary>"No issues yet" under All, "No issues with this status" under a status.</summary>
    public string EmptyTitleKey => Filter == "all" ? "web.issues.list.empty.title" : "web.issues.list.noMatches";

    /// <summary>The empty card's hint shows only under All.</summary>
    public bool ShowsEmptyDetail => Filter == "all";

    /// <summary>A known filter, or <c>all</c> (WebUI <c>parseFilter</c>).</summary>
    public static string ParseFilter(string? value) =>
        value is IssueReport.Open or IssueReport.Resolved or IssueReport.Dismissed ? value : "all";

    /// <summary>Shows a status filter's reports, reading them again.</summary>
    public Task SetFilterAsync(string? filter)
    {
        var next = ParseFilter(filter);
        if (next == Filter && !_stale && _loadedFilter == next && !LoadFailed) return Task.CompletedTask;
        Filter = next;
        return ReloadAsync(showSkeleton: true);
    }

    /// <summary>Discards another viewer's rows, paging cursor, and pending reads without starting a new read.</summary>
    public void ClearIfOwnerChanged(ApiIdentityContext owner)
    {
        if (_owner is { } previous && previous != owner) Clear();
    }

    /// <summary>
    /// The page became visible: read the list unless the one shown is for this viewer and filter, younger than
    /// 30 seconds, and nothing changed since. A list for another viewer is cleared first.
    /// </summary>
    public Task EnsureLoadedAsync()
    {
        var owner = _api.CaptureIdentityContext();
        ClearIfOwnerChanged(owner);
        var fresh = !_stale && _loadedFilter == Filter && _owner == owner && _loadedRevision == _api.ReportsRevision &&
            _clock.GetElapsedTime(_loadedAt) < StaleAfter;
        if (fresh) return Task.CompletedTask;
        // A read already under way for this viewer and filter answers this visit too.
        if (_reading is { IsCompleted: false } reading && _readingKey == (owner, Filter)) return reading;
        return ReloadAsync(showSkeleton: Rows.Count == 0);
    }

    private Task? _reading;
    private (ApiIdentityContext, string)? _readingKey;

    /// <summary>A write to the viewer's reports: the next visit reads the list again.</summary>
    public void Invalidate() => _stale = true;

    /// <summary>Try again after a failed read.</summary>
    public Task RetryAsync() => ReloadAsync(showSkeleton: true);

    /// <summary>
    /// Reads the first page. With <paramref name="showSkeleton"/> the rows are cleared and the skeleton shows; without it the
    /// rows shown stay until the answer replaces them (a refresh after an action).
    /// </summary>
    public Task ReloadAsync(bool showSkeleton = false)
    {
        var task = ReadFirstPageAsync(showSkeleton);
        if (!task.IsCompleted) { _reading = task; _readingKey = (_api.CaptureIdentityContext(), Filter); }
        return task;
    }

    private async Task ReadFirstPageAsync(bool showSkeleton)
    {
        var generation = ++_generation;
        _load?.Cancel();
        _load = new CancellationTokenSource();
        var ct = _load.Token;
        var owner = _api.CaptureIdentityContext();
        var filter = Filter;
        var revision = _api.ReportsRevision;
        if (showSkeleton || _owner != owner) Rows.Clear();
        _owner = owner;
        IsLoadingMore = false;
        LoadFailed = false;
        IsLoading = Rows.Count == 0;
        OnPropertyChanged(nameof(IsEmpty));
        try
        {
            var page = await ReadAsync(null, filter, ct);
            if (generation != _generation) return;
            _visited.Clear();
            Rows.Clear();
            foreach (var report in page.Items) Rows.Add(report);
            _nextCursor = page.NextCursor;
            HasMore = page.NextCursor != null;
            _loadedFilter = filter;
            _loadedAt = _clock.GetTimestamp();
            _stale = false;
            _loadedRevision = revision;
        }
        catch (OperationCanceledException) when (generation != _generation || ct.IsCancellationRequested) { return; }
        catch (Exception error)
        {
            if (generation != _generation) return;
            // A refused refresh keeps the rows it has (WebUI keeps a query's data); only an empty list shows the error.
            LoadFailed = Rows.Count == 0;
            if (Rows.Count == 0) HasMore = false;
            if (error is ApiException { ProblemType: "capability_disabled" }) ReportingRefused?.Invoke();
        }
        finally
        {
            if (generation == _generation)
            {
                IsLoading = false;
                OnPropertyChanged(nameof(IsEmpty));
            }
        }
    }

    /// <summary>Reads the next page. A failure keeps the rows and leaves Load more to try again.</summary>
    public async Task LoadMoreAsync()
    {
        if (!HasMore || IsLoadingMore || IsLoading || _nextCursor is not { } cursor) return;
        var generation = _generation;
        var ct = _load?.Token ?? CancellationToken.None;
        IsLoadingMore = true;
        try
        {
            var page = await ReadAsync(cursor, Filter, ct);
            if (generation != _generation) return;
            _visited.Add(cursor);
            var known = Rows.Select(row => row.Id).ToHashSet(StringComparer.Ordinal);
            foreach (var report in page.Items)
                if (known.Add(report.Id)) Rows.Add(report);
            // A cursor the list already visited would loop: stop there.
            _nextCursor = IssuesApi.NextPageCursor(page, _visited);
            HasMore = _nextCursor != null;
        }
        catch (OperationCanceledException) when (generation != _generation || ct.IsCancellationRequested) { }
        catch (Exception error)
        {
            if (generation == _generation && error is ApiException { ProblemType: "capability_disabled" }) ReportingRefused?.Invoke();
        }
        finally
        {
            if (generation == _generation)
            {
                IsLoadingMore = false;
                OnPropertyChanged(nameof(IsEmpty));
            }
        }
    }

    /// <summary>Forgets the rows (a viewer change).</summary>
    public void Clear()
    {
        _generation++;
        _load?.Cancel();
        Rows.Clear();
        _visited.Clear();
        _nextCursor = null;
        _owner = null;
        _stale = true;
        HasMore = false;
        IsLoading = false;
        IsLoadingMore = false;
        LoadFailed = false;
        OnPropertyChanged(nameof(IsEmpty));
    }

    partial void OnFilterChanged(string value)
    {
        OnPropertyChanged(nameof(EmptyTitleKey));
        OnPropertyChanged(nameof(ShowsEmptyDetail));
    }

    private async Task<IssueReportPage> ReadAsync(string? cursor, string filter, CancellationToken ct)
    {
        var status = filter == "all" ? null : filter;
        try { return await _api.ListAsync(status, null, cursor, ct); }
        catch (Exception error) when (Retryable(error) && !ct.IsCancellationRequested)
        {
            await _delay(RetryDelay, ct);
            return await _api.ListAsync(status, null, cursor, ct);
        }
    }

    /// <summary>The WebUI's query retry rule: once, except for an answer about the caller or the resource, or a timeout.</summary>
    internal static bool Retryable(Exception error) => error switch
    {
        OperationCanceledException => false,
        TimeoutException => false,
        ApiException { StatusCode: 401 or 403 or 404 } => false,
        ApiException { ProblemType: "capability_disabled" } => false,
        _ => true,
    };
}
