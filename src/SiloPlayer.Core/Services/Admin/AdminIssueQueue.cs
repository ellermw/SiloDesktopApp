using SiloPlayer.Core.Api;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Models.Admin;
using SiloPlayer.Core.Models.Issues;

namespace SiloPlayer.Core.Services.Admin;

/// <summary>The selected issue query and its pages, owned by the current admin view.</summary>
public sealed class AdminIssueQueue(AdminIssuesApi api, MonitorAuthorityLease owner, AdminRouteRequest request,
    AdminIssueCountStore? counts = null) : IDisposable
{
    private CancellationTokenSource? _read;
    private readonly HashSet<string> _visited = new(StringComparer.Ordinal);
    private bool _disposed;

    public event Action? Changed;
    public AdminIssueFilter Filter { get; private set; } = new(StatusOf(request.Get("status")), ContentId: NonEmpty(request.Get("content_id")));
    public IReadOnlyList<AdminIssue> Rows { get; private set; } = [];
    public bool Loading { get; private set; }
    public bool LoadingMore { get; private set; }
    public string? NextCursor { get; private set; }
    public string? Error { get; private set; }
    public bool Filtered => Filter.Search != null || Filter.Category != null || Filter.ContentId != null;

    public Task SetFilterAsync(AdminIssueFilter filter) => Filter == filter ? Task.CompletedTask : ReadAsync(filter);
    public Task RefreshAsync() => ReadAsync(Filter);
    public Task MoreAsync() => Loading || LoadingMore || NextCursor == null ? Task.CompletedTask : ReadAsync(Filter, NextCursor);

    private async Task ReadAsync(AdminIssueFilter filter, string? cursor = null)
    {
        if (_disposed || !owner.IsCurrent) return;
        _read?.Cancel();
        using var read = CancellationTokenSource.CreateLinkedTokenSource(owner.Token);
        _read = read;
        if (cursor == null)
        {
            if (Filter.Status != filter.Status) Rows = [];
            NextCursor = null;
            _visited.Clear();
        }
        Filter = filter;
        Loading = cursor == null;
        LoadingMore = cursor != null;
        Error = null;
        Changed?.Invoke();
        try
        {
            var page = await api.ListQueueAsync(owner, filter, cursor, read.Token);
            if (!Current(read)) return;
            if (cursor != null) _visited.Add(cursor);
            Rows = (cursor == null ? page.Items : Rows.Concat(page.Items)).DistinctBy(row => row.Id).ToArray();
            NextCursor = page.NextCursor is { } next && !_visited.Contains(next) ? next : null;
        }
        catch (Exception error)
        {
            if (Current(read))
            {
                Error = error is ApiException problem ? ApiProblemText.Display(problem)
                    : cursor == null && Rows.Count == 0 ? "" : AdminIssuesText.T("web.admin.issues.queue.moreFailed");
                if (cursor == null && error is ApiException { StatusCode: 404 or 501 }) counts?.MarkQueueUnsupported(owner);
            }
        }
        finally
        {
            if (ReferenceEquals(_read, read))
            {
                _read = null;
                Loading = LoadingMore = false;
                if (!_disposed && owner.IsCurrent) Changed?.Invoke();
            }
        }
    }

    public string? TitleFilterName()
    {
        if (Filter.ContentId is not { } id) return null;
        if (Rows.FirstOrDefault(row => row.Target.ContentId == id) is { } exact)
            return IssueText.TargetName(ViewerTarget(exact.Target));
        return Rows.FirstOrDefault(row => row.Target.SeriesId == id && !string.IsNullOrEmpty(row.Target.Title))?.Target.Title;
    }

    public static string StatusOf(string? value) => value is "resolved" or "dismissed" ? value : "open";
    public static string? NonEmpty(string? value) => string.IsNullOrEmpty(value) ? null : value;
    public static bool HasVersion(AdminIssue issue) => issue.Target.Kind is "movie" or "episode";
    public static string VersionLabel(AdminIssueVersion? version) => IssueText.VersionLabel(version == null ? null : new IssueVersion
    {
        Label = version.Label, Resolution = version.Resolution,
    });
    public static IssueTarget ViewerTarget(AdminIssueTarget target) => new()
    {
        Kind = target.Kind, ContentId = target.ContentId, SeriesId = target.SeriesId, Title = target.Title,
        EpisodeTitle = target.EpisodeTitle, SeasonNumber = target.SeasonNumber, EpisodeNumber = target.EpisodeNumber, Year = target.Year,
    };

    private bool Current(CancellationTokenSource read) =>
        !_disposed && ReferenceEquals(_read, read) && owner.IsCurrent && !read.IsCancellationRequested;

    public void Dispose()
    {
        _disposed = true;
        _read?.Cancel();
        _read = null;
    }
}
