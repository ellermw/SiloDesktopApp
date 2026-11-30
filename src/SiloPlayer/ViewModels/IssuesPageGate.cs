using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Services;

namespace SiloPlayer.ViewModels;

/// <summary>What an issue page may show while it waits on the reporting status.</summary>
public enum IssuesGateState
{
    /// <summary>No answer yet: "Loading…".</summary>
    Loading,
    /// <summary>The status could not be read and none is known: the load error and Try again.</summary>
    Failed,
    /// <summary>This viewer can report issues: the page shows.</summary>
    Open,
    /// <summary>Reporting is off, not allowed, or the server has no issues: the page goes Home.</summary>
    Closed,
}

/// <summary>
/// WebUI <c>RequireIssuesEnabled</c> (App.tsx at bc17dc056): the Issues list and one issue show only while the
/// viewer can report issues. A status that failed to load is unknown, not off, so it offers a retry; turning
/// reporting off while a page is open takes the viewer Home. Free of WinUI so its rules are unit tested.
/// </summary>
public sealed class IssuesPageGate(IssueStatusStore status)
{
    public IssuesGateState State { get; private set; } = IssuesGateState.Loading;

    /// <summary>The failed read behind <see cref="IssuesGateState.Failed"/>.</summary>
    public Exception? Error { get; private set; }

    /// <summary>Raised whenever <see cref="State"/> changes, on the thread that changed it.</summary>
    public event Action? Changed;

    /// <summary>Reads the status (reusing a fresh answer) and settles the state. A cancelled visit leaves it as it was.</summary>
    public async Task EvaluateAsync(CancellationToken ct = default)
    {
        if (status.Current is { } known) Set(known.CanReport ? IssuesGateState.Open : IssuesGateState.Closed, null);
        else Set(IssuesGateState.Loading, null);
        try
        {
            var answer = await status.GetAsync(ct);
            Set(answer.CanReport ? IssuesGateState.Open : IssuesGateState.Closed, null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception error)
        {
            // The last answer for this viewer stands (WebUI keeps a query's data); without one the status is unknown.
            if (status.Current is { } last) Set(last.CanReport ? IssuesGateState.Open : IssuesGateState.Closed, null);
            else Set(IssuesGateState.Failed, error);
        }
    }

    /// <summary>The status store published a change: follow it. A forgotten answer (viewer changed) waits for a new read.</summary>
    public void Follow()
    {
        if (status.Current is { } known) Set(known.CanReport ? IssuesGateState.Open : IssuesGateState.Closed, null);
        else if (State != IssuesGateState.Failed) Set(IssuesGateState.Loading, null);
    }

    /// <summary>
    /// WebUI <c>loadErrorDescription</c>: a read that ran out its deadline says the server is not answering;
    /// anything else reads the shared generic line.
    /// </summary>
    public static string ErrorText(Exception? error) =>
        error is TimeoutException or OperationCanceledException || error?.InnerException is TimeoutException
            ? AppStrings.Get("web.common.ui.loadError.timeout")
            : AppStrings.Get("web.common.ui.loadError.generic");

    private void Set(IssuesGateState state, Exception? error)
    {
        var changed = state != State || !ReferenceEquals(error, Error);
        State = state;
        Error = error;
        if (changed) Changed?.Invoke();
    }
}
