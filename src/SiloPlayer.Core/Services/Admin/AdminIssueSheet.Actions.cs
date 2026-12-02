using SiloPlayer.Core.Api;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Models.Admin;

namespace SiloPlayer.Core.Services.Admin;

public enum AdminIssueCommand { Resolve, Dismiss, Reopen, Delete, Forward, Reply }

public sealed record AdminIssueActionResult(bool Accepted, bool Deleted = false, string? Message = null, bool Conflict = false);

public sealed partial class AdminIssueSheet
{
    public const int NoteLimit = 2000;
    public bool Busy { get; private set; }

    public static bool CanForward(AdminIssue issue) => issue.Status == "open" && issue.Tracker.State is "failed" or "unsupported";

    public async Task<AdminIssueActionResult> ActAsync(AdminIssueCommand command, AdminIssueDetail reviewed,
        string? text = null, string? reportId = null, Func<Task>? refreshSurfaces = null)
    {
        if (!IsCurrent || Busy || reviewed.Id != _id || !CanSend(command, reviewed, text))
            return new(false);
        Busy = true;
        Changed?.Invoke();
        var result = new AdminIssueActionResult(false);
        try
        {
            var note = AdminIssueQueue.NonEmpty(text?.Trim());
            switch (command)
            {
                case AdminIssueCommand.Resolve:
                case AdminIssueCommand.Dismiss:
                case AdminIssueCommand.Reopen:
                    var status = command == AdminIssueCommand.Resolve ? "resolved" :
                        command == AdminIssueCommand.Dismiss ? "dismissed" : "open";
                    await _api.UpdateIssueAsync(_owner, _id, reviewed.ETag, new(status, note));
                    break;
                case AdminIssueCommand.Delete:
                    await _api.DeleteIssueAsync(_owner, _id, reviewed.ETag);
                    break;
                case AdminIssueCommand.Forward:
                    await _api.ForwardIssueAsync(_owner, _id);
                    break;
                case AdminIssueCommand.Reply:
                    var recipient = reviewed.Reports.Any(report => report.Id == reportId) ? reportId : null;
                    await _api.ReplyAsync(_owner, _id, new(note!, recipient));
                    break;
            }
            result = new(true, command == AdminIssueCommand.Delete);
        }
        catch (Exception error) when (_owner.IsCurrent)
        {
            var reload = T("errors.reloadFirst");
            var message = error switch
            {
                ApiException problem => ApiProblemText.Display(problem),
                InvalidOperationException invalid when invalid.Message == reload => reload,
                _ => T(command == AdminIssueCommand.Delete ? "toast.deleteFailed" : "toast.failed"),
            };
            result = new(false, Message: message, Conflict: AdminIssuesApi.IsEditConflict(error));
        }
        catch (Exception) { } // Nothing owned by a retired sheet can update its successor.
        finally
        {
            try
            {
                if (_owner.IsCurrent)
                {
                    if (result.Deleted) Detail = null;
                    await Task.WhenAll(IsCurrent && !result.Deleted ? RefreshAsync() : Task.CompletedTask,
                        refreshSurfaces?.Invoke() ?? Task.CompletedTask);
                }
            }
            finally
            {
                Busy = false;
                if (IsCurrent && !result.Deleted) Changed?.Invoke();
            }
        }
        return result;
    }

    private static bool CanSend(AdminIssueCommand command, AdminIssue issue, string? text) => command switch
    {
        AdminIssueCommand.Resolve or AdminIssueCommand.Dismiss => issue.Status == "open" && (text?.Length ?? 0) <= NoteLimit,
        AdminIssueCommand.Reopen => issue.Status is "resolved" or "dismissed",
        AdminIssueCommand.Forward => CanForward(issue),
        AdminIssueCommand.Reply => !string.IsNullOrWhiteSpace(text) && text.Length <= NoteLimit,
        AdminIssueCommand.Delete => true,
        _ => false,
    };
}
