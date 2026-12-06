using CommunityToolkit.Mvvm.ComponentModel;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Models.Issues;
using SiloPlayer.Core.Services;

namespace SiloPlayer.ViewModels;

/// <summary>Why one issue could not be shown.</summary>
public enum IssueDetailLoadError
{
    None,
    /// <summary>404: "This issue doesn't exist or was withdrawn." with no retry.</summary>
    NotFound,
    /// <summary>Anything else: "Couldn't load this issue." with Try again.</summary>
    Failed,
}

/// <summary>What an action on the issue came to: the toast to show, and whether the issue is gone.</summary>
public sealed record IssueActionOutcome(bool Succeeded, string Message, bool Withdrawn = false);

/// <summary>
/// One of the viewer's issues (WebUI <c>pages/IssueDetail.tsx</c> and <c>useIssueReport</c> / <c>useIssueReportAction</c> at bc17dc056):
/// the report with its timeline, a comment, reopen, "It's fixed for me" and withdraw. Every action, refused or not, reads the
/// report again (an administrator may have acted first), except a withdrawal that succeeded. Buttons are disabled while an
/// action runs. A failed read is retried once, except a 404, 401, 403 or timeout. Free of WinUI so its rules are unit tested.
/// </summary>
public sealed partial class IssueDetailViewModel : ObservableObject
{
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(1);
    private readonly IssuesApi _api;
    private readonly IssueStatusStore _status;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private CancellationTokenSource? _visit;
    private long _generation;

    public IssueDetailViewModel(IssuesApi api, IssueStatusStore status, Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        _api = api;
        _status = status;
        _delay = delay ?? Task.Delay;
    }

    public string? ReportId { get; private set; }

    [ObservableProperty] private IssueReport? _report;
    /// <summary>The report is being read for the first time (skeletons).</summary>
    [ObservableProperty] private bool _isLoading;
    [ObservableProperty] private IssueDetailLoadError _loadError;
    /// <summary>An action is running: every action button is disabled.</summary>
    [ObservableProperty] private bool _isActionPending;

    /// <summary>The reread an action started, for callers that wait for the page to show its result.</summary>
    public Task PendingRefresh { get; private set; } = Task.CompletedTask;

    /// <summary>
    /// The comment form shows for a report the viewer can still open, while reporting is available on this server and
    /// takes comments (WebUI: <c>status.data.state === "available" &amp;&amp; comments_supported</c>).
    /// </summary>
    public bool CommentsAllowed => Report is { Receipt: false } && _status.Current is { State: IssueFeatureStatus.Available, CommentsSupported: true };

    public bool IsClosed => Report is { } report && report.Status != IssueReport.Open;

    /// <summary>Over the 2000-character limit ("Keep it under 2000 characters.").</summary>
    public static bool CommentTooLong(string? text) => (text?.Length ?? 0) > IssuesApi.DescriptionMax;

    /// <summary>Send is enabled for text that is not blank and within the limit.</summary>
    public static bool CanSendComment(string? text) => !string.IsNullOrWhiteSpace(text) && !CommentTooLong(text);

    /// <summary>Opens <paramref name="reportId"/>: skeletons, then the report or why it could not load.</summary>
    public Task LoadAsync(string reportId)
    {
        ReportId = reportId;
        Report = null;
        _visit?.Cancel();
        _visit = new CancellationTokenSource();
        return ReadAsync(initial: true);
    }

    /// <summary>Try again after a failed load.</summary>
    public Task RetryAsync() => ReadAsync(initial: true);

    /// <summary>Reads the report again in place; a refused reread keeps the report shown.</summary>
    public Task RefreshAsync() => ReadAsync(initial: false);

    /// <summary>The page left: answers that arrive later are dropped.</summary>
    public void Close()
    {
        _generation++;
        _visit?.Cancel();
    }

    /// <summary>
    /// Adds a comment. When the report says its comments go to the tracker (<c>comments_shared_with_tracker</c>) the form told the viewer so,
    /// and the comment says it was shown (<c>tracker_disclosure_shown</c>); without that the comment stays on the server.
    /// </summary>
    public Task<IssueActionOutcome> CommentAsync(string text)
    {
        var sharingShown = Report is { CommentsSharedWithTracker: true };
        return ActAsync(id => _api.CommentAsync(id, text.Trim(), trackerDisclosureShown: sharingShown), success: null, reopen: false);
    }

    /// <summary>"It's fixed for me".</summary>
    public Task<IssueActionOutcome> ResolveAsync() =>
        ActAsync(id => _api.ResolveAsync(id), "web.issues.detail.fixedThanks", reopen: false);

    public Task<IssueActionOutcome> ReopenAsync() =>
        ActAsync(id => _api.ReopenAsync(id), "web.issues.detail.reopened", reopen: true);

    public async Task<IssueActionOutcome> WithdrawAsync()
    {
        if (ReportId is not { } id || IsActionPending) return new(false, "");
        IsActionPending = true;
        try
        {
            await _api.WithdrawAsync(id);
            Close();
            return new(true, AppStrings.Get("web.issues.detail.withdrawn"), Withdrawn: true);
        }
        catch (Exception error)
        {
            IsActionPending = false;
            PendingRefresh = RefreshAsync();
            return new(false, IssueText.ActionErrorText(error));
        }
        finally { IsActionPending = false; }
    }

    private async Task<IssueActionOutcome> ActAsync<T>(Func<string, Task<T>> action, string? success, bool reopen)
    {
        if (ReportId is not { } id || IsActionPending) return new(false, "");
        IsActionPending = true;
        IssueActionOutcome outcome;
        try
        {
            var answer = await action(id);
            // A resolve or reopen answers with the report: show it at once, then read the timeline that may not ride on it.
            if (answer is IssueReport report && report.Id == id) Report = report;
            outcome = new(true, success == null ? "" : AppStrings.Get(success));
        }
        catch (Exception error)
        {
            // A reopen another open report covers says so; anything else shows the server's words or "Something went wrong".
            outcome = new(false, reopen ? IssueText.ReopenErrorText(error) : IssueText.ActionErrorText(error));
        }
        IsActionPending = false;
        PendingRefresh = RefreshAsync();
        return outcome;
    }

    private async Task ReadAsync(bool initial)
    {
        if (ReportId is not { } id) return;
        var generation = ++_generation;
        var ct = _visit?.Token ?? CancellationToken.None;
        if (initial)
        {
            IsLoading = Report == null;
            LoadError = IssueDetailLoadError.None;
        }
        try
        {
            var report = await ReadWithRetryAsync(id, ct);
            if (generation != _generation) return;
            Report = report;
            LoadError = IssueDetailLoadError.None;
        }
        catch (OperationCanceledException) when (generation != _generation || ct.IsCancellationRequested) { }
        catch (Exception error)
        {
            if (generation != _generation) return;
            // A reread that fails keeps the report shown (WebUI keeps a query's data); a report that is gone is not kept.
            if (Report == null || IssuesApi.IsNotFound(error))
            {
                Report = null;
                LoadError = IssuesApi.IsNotFound(error) ? IssueDetailLoadError.NotFound : IssueDetailLoadError.Failed;
            }
        }
        finally
        {
            if (generation == _generation) IsLoading = false;
        }
    }

    private async Task<IssueReport> ReadWithRetryAsync(string id, CancellationToken ct)
    {
        try { return await _api.GetAsync(id, ct); }
        catch (Exception error) when (IssuesListViewModel.Retryable(error) && !ct.IsCancellationRequested)
        {
            await _delay(RetryDelay, ct);
            return await _api.GetAsync(id, ct);
        }
    }

    partial void OnReportChanged(IssueReport? value)
    {
        OnPropertyChanged(nameof(CommentsAllowed));
        OnPropertyChanged(nameof(IsClosed));
    }
}
