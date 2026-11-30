using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using SiloPlayer.Services;
using SiloPlayer.Views.Admin;

internal static partial class AdminIssuesNativeFixture
{
    private sealed partial class Server
    {
        public bool ActionMode, Deleted;
        public int Revision, WriteStatus;
        public string ActionStatus = "open", ActionTracker = "failed";
        public string? SentTag, SentNote, SentRecipient, SentReply;
        public int Mutations;
        public bool ReceivedConflict;
        public TaskCompletionSource? WriteGate;
        public string ActionTag => Revision == 0 ? "\"reviewed\"" : $"\"issue-{Revision}\"";
        private string? _storedNote, _storedReply, _storedRecipient;

        partial void HandleAction(HttpRequestMessage request, string path, CancellationToken ct, ref Task<HttpResponseMessage?>? answer)
        {
            if (request.Method != HttpMethod.Get && (path == Issues + "/primary" || path.StartsWith(Issues + "/primary/", StringComparison.Ordinal)))
                answer = WriteAsync(request, path, ct);
        }

        private async Task<HttpResponseMessage?> WriteAsync(HttpRequestMessage request, string path, CancellationToken ct)
        {
            Mutations++;
            SentTag = request.Headers.IfMatch.SingleOrDefault()?.ToString();
            if (WriteGate is { } gate) await gate.Task.WaitAsync(ct);
            if (request.Method is { } method && (method == HttpMethod.Patch || method == HttpMethod.Delete) && SentTag != ActionTag)
            {
                ReceivedConflict = true;
                return Problem(412, "Issue changed since you opened it.");
            }
            if (WriteStatus != 0) return Problem(WriteStatus, WriteStatus switch
            {
                409 when path.EndsWith("/forward", StringComparison.Ordinal) => "The active tracker is unavailable.",
                409 => "An open issue already exists.",
                422 => "The resolution note was refused.",
                428 => "Delete requires a current review.",
                429 => "Reply rate limit reached.",
                _ => "Issue action was refused.",
            });
            if (request.Method == HttpMethod.Delete)
            {
                Deleted = true;
                return new(HttpStatusCode.NoContent);
            }
            if (path.EndsWith("/forward", StringComparison.Ordinal))
            {
                ActionTracker = "pending";
                Revision++;
                return new(HttpStatusCode.Accepted);
            }
            using var document = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            var body = document.RootElement;
            if (path.EndsWith("/replies", StringComparison.Ordinal))
            {
                _storedReply = SentReply = body.GetProperty("body").GetString();
                _storedRecipient = SentRecipient = body.TryGetProperty("report_id", out var recipient) ? recipient.GetString() : null;
                Revision++;
                return Json("""{"id":"reply","kind":"comment"}""", HttpStatusCode.Created);
            }
            ActionStatus = body.GetProperty("status").GetString()!;
            SentNote = body.TryGetProperty("note", out var note) ? note.GetString() : null;
            _storedNote = SentNote;
            Revision++;
            return Json(DetailJson());
        }

        partial void UpdateDetail(JsonObject issue)
        {
            if (!ActionMode) return;
            issue["etag"] = ActionTag;
            issue["status"] = ActionStatus;
            issue["tracker"]!["state"] = ActionTracker;
            if (_storedNote != null) issue["resolution_note"] = _storedNote;
            if (_storedReply != null)
                issue["activity"]!.AsArray().Add(new JsonObject
                {
                    ["id"] = "reply", ["kind"] = "comment", ["author"] = "admin",
                    ["audience"] = _storedRecipient == null ? "reporters" : "report",
                    ["report_id"] = _storedRecipient, ["body"] = _storedReply, ["created_at"] = "2026-11-30T12:00:00Z",
                });
        }
    }

    static partial void RunActions(Window window, Grid host, AdminIssuesPage page, AccessibilityService accessibility, Server server, ref Task? actions) =>
        actions = ExerciseActionsAsync(window, host, page, accessibility, server);

    private static async Task ExerciseActionsAsync(Window window, Grid host, AdminIssuesPage page, AccessibilityService accessibility, Server server)
    {
        server.ActionMode = true;
        Click(page, "AdminIssueRow_primary");
        await Until(() => Find<Button>(host, "AdminIssueResolve") is { IsLoaded: true }, "sheet commands");
        var sheet = Find<FrameworkElement>(host, "AdminIssueSheet")!;
        await Captures(window, host, accessibility, "actions-open", sheet, offset: 0);
        Check(Find<FrameworkElement>(sheet, "AdminIssueCommands") != null &&
            Find<FrameworkElement>(Visuals(sheet).OfType<ScrollViewer>().First(), "AdminIssueCommands") == null,
            "issue commands sit outside the sheet scroll");

        ContentDialog? CurrentDialog() => VisualTreeHelper.GetOpenPopupsForXamlRoot(host.XamlRoot)
            .SelectMany(popup => Visuals(popup.Child)).OfType<ContentDialog>()
            .FirstOrDefault(dialog => AutomationProperties.GetAutomationId(dialog) == "AdminIssueActionDialog");
        async Task<ContentDialog> Prompt(string id)
        {
            await Until(() => !page.IssueActionDialogOpen, "dialog ownership released");
            Click(sheet, id);
            await Until(() => CurrentDialog() is { IsLoaded: true }, "action dialog");
            return CurrentDialog()!;
        }
        async Task Closed() => await Until(() => !page.IssueActionDialogOpen && CurrentDialog() == null, "action dialog closed");
        bool OpenCountShown(int count) =>
            Find<Button>(page, "AdminIssuesTab_open") is { } tab && AutomationProperties.GetName(tab) == $"Open {count}" &&
            Visuals(host).OfType<Border>().Any(badge => AutomationProperties.GetName(badge) == $", {count} open issues");
        async Task SendReply()
        {
            await Until(() => Find<Button>(sheet, "AdminIssueSendReply") is { IsEnabled: true, IsLoaded: true }, "reply draft is ready to send");
            var sent = server.Mutations;
            Click(sheet, "AdminIssueSendReply");
            await Until(() => server.Mutations == sent + 1, "one reply request reaches the server");
        }

        var resolve = await Prompt("AdminIssueResolve");
        Check(resolve.Title?.ToString() == "Resolve this issue?" && HasText(resolve, "Reporters are notified"), "resolve asks for an optional note");
        await DialogCaptures(window, host, accessibility, resolve, "resolve");
        var note = Find<TextBox>(resolve, "AdminIssueStatusNote")!;
        note.Text = new string('x', 2001);
        await Until(() => !resolve.IsPrimaryButtonEnabled && HasText(resolve, "characters."), "long resolve note blocks confirmation");
        await DialogCaptures(window, host, accessibility, resolve, "resolve-validation");
        note.Text = "Review the subtitle source.";
        server.Revision++;
        var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        server.WriteGate = pending;
        try
        {
            await InvokeDialogAsync(resolve, "Resolve");
            await Until(() => page.Issue?.Busy == true && !resolve.IsPrimaryButtonEnabled &&
                Find<Button>(sheet, "AdminIssueDismiss")?.IsEnabled == false, "other commands are disabled during a write");
            await DialogCaptures(window, host, accessibility, resolve, "resolve-pending");
        }
        finally { server.WriteGate = null; pending.TrySetResult(); }
        await Until(() => HasText(host, "Issue changed since you opened it.") &&
            page.Issue?.Detail?.ETag == server.ActionTag && resolve.IsPrimaryButtonEnabled, "stale validator refreshes issue and toasts refusal");
        Check(server.ReceivedConflict && server.SentTag == "\"reviewed\"" && note.Text == "Review the subtitle source.",
            "412 retains the draft and uses the opening validator");
        await Captures(window, host, accessibility, "actions-resolve-conflict-toast", sheet);
        await DialogCaptures(window, host, accessibility, resolve, "resolve-conflict");
        await InvokeDialogAsync(resolve, "Cancel");
        await Closed();

        resolve = await Prompt("AdminIssueResolve");
        Find<TextBox>(resolve, "AdminIssueStatusNote")!.Text = "  Subtitles repaired.  ";
        await InvokeDialogAsync(resolve, "Resolve");
        await Closed();
        await Resize(window, host, 1440);
        await Until(() => Find<Button>(sheet, "AdminIssueReopen") is { IsEnabled: true } &&
            page.Queue?.Rows.Count == 0 && OpenCountShown(6), "resolve rereads the sheet, queue and badge count");
        Check(server.SentNote == "Subtitles repaired." && HasText(sheet, "Subtitles repaired."), "resolve stores the trimmed note");
        await Captures(window, host, accessibility, "actions-resolved", sheet, offset: 0);
        server.WriteStatus = 409;
        Click(sheet, "AdminIssueReopen");
        await Until(() => HasText(host, "An open issue already exists.") && page.Issue?.Busy == false, "reopen collision toasts the server message");
        await Captures(window, host, accessibility, "actions-reopen-refusal", sheet);
        server.WriteStatus = 0;
        Click(sheet, "AdminIssueReopen");
        await Resize(window, host, 1440);
        await Until(() => !page.Issue!.Busy && Find<Button>(sheet, "AdminIssueResolve") is { IsEnabled: true } &&
            page.Queue?.Rows.Count == 1 && OpenCountShown(7), "reopen restores queue, commands and open count");
        await Captures(window, host, accessibility, "actions-reopened", sheet);

        var dismiss = await Prompt("AdminIssueDismiss");
        Check(dismiss.Title?.ToString() == "Dismiss this issue?" && Find<TextBox>(dismiss, "AdminIssueStatusNote") != null,
            "dismiss has its own note prompt");
        await DialogCaptures(window, host, accessibility, dismiss, "dismiss");
        server.WriteStatus = 422;
        var dismissNote = Find<TextBox>(dismiss, "AdminIssueStatusNote")!;
        dismissNote.Text = "Unconfirmed observation.";
        await InvokeDialogAsync(dismiss, "Dismiss");
        await Until(() => HasText(host, "The resolution note was refused.") && dismiss.IsPrimaryButtonEnabled,
            "dismiss validation refusal keeps its dialog open");
        Check(dismissNote.Text == "Unconfirmed observation." && server.ActionStatus == "open", "dismiss refusal retains the note and status");
        await Captures(window, host, accessibility, "actions-dismiss-refusal-toast", sheet);
        server.WriteStatus = 0;
        dismissNote.Text = "";
        await InvokeDialogAsync(dismiss, "Dismiss");
        await Closed();
        await Until(() => Find<Button>(sheet, "AdminIssueReopen") is { IsEnabled: true } && server.ActionStatus == "dismissed", "dismiss accepted");
        Check(server.SentNote == null, "dismiss omits an empty note");
        await Captures(window, host, accessibility, "actions-dismissed", sheet);
        Click(sheet, "AdminIssueReopen");
        await Until(() => Find<Button>(sheet, "AdminIssueForward") is { IsEnabled: true }, "open failed tracker offers forwarding");
        server.WriteStatus = 409;
        Click(sheet, "AdminIssueForward");
        await Until(() => HasText(host, "The active tracker is unavailable.") && Find<Button>(sheet, "AdminIssueForward") is { IsEnabled: true },
            "tracker refusal shows the server message and leaves the retry available");
        await Captures(window, host, accessibility, "actions-forward-refusal", sheet, offset: 0);
        server.WriteStatus = 0;
        Click(sheet, "AdminIssueForward");
        await Until(() => !page.Issue!.Busy && Find<Button>(sheet, "AdminIssueForward") == null && HasText(sheet, "Sending to tracker"),
            "sending again rereads tracker state and removes its command");
        Check(server.SentTag == null, "forward uses the server's coalescing command");
        await Captures(window, host, accessibility, "actions-forwarded", sheet, offset: 0);

        var body = Find<TextBox>(sheet, "AdminIssueReplyBody")!;
        body.Text = new string('x', 2001);
        await Until(() => Find<Button>(sheet, "AdminIssueSendReply")?.IsEnabled == false && HasText(sheet, "characters."), "long reply is refused locally");
        await Captures(window, host, accessibility, "actions-reply-validation", sheet);
        Click(sheet, "AdminIssueReplyTo_r1");
        await Until(() => Find<ComboBox>(sheet, "AdminIssueReplyRecipient")?.SelectedItem is ComboBoxItem { Tag: "r1" }, "report Reply selects one reporter");
        body.Text = "  Can you confirm playback now?  ";
        await SendReply();
        await Until(() => !page.Issue!.Busy && Find<TextBox>(sheet, "AdminIssueReplyBody")?.Text.Length == 0 &&
            Find<Button>(sheet, "AdminIssueSendReply")?.IsEnabled == false &&
            HasText(sheet, "Can you confirm playback now?"), "accepted reply appears in the timeline and disarms the empty composer");
        Check(server.SentRecipient == "r1" && server.SentReply == "Can you confirm playback now?", "private reply uses the selected reporter");
        await Captures(window, host, accessibility, "actions-reply-one", sheet, offset: double.PositiveInfinity);
        Find<ComboBox>(sheet, "AdminIssueReplyRecipient")!.SelectedIndex = 0;
        Find<TextBox>(sheet, "AdminIssueReplyBody")!.Text = "Playback is ready.";
        server.WriteStatus = 429;
        await SendReply();
        await Until(() => HasText(host, "Reply rate limit reached.") && !page.Issue!.Busy, "reply refusal preserves the draft");
        Check(Find<TextBox>(sheet, "AdminIssueReplyBody")?.Text == "Playback is ready.", "reply text remains after refusal");
        await Captures(window, host, accessibility, "actions-reply-refusal", sheet);
        server.WriteStatus = 0;
        await SendReply();
        await Until(() => !page.Issue!.Busy && Find<TextBox>(sheet, "AdminIssueReplyBody")?.Text.Length == 0 &&
            Find<Button>(sheet, "AdminIssueSendReply")?.IsEnabled == false && HasText(sheet, "Playback is ready."),
            "reply to all is appended");
        Check(server.SentRecipient == null && server.SentTag == null, "reply to all omits the recipient");
        await Captures(window, host, accessibility, "actions-reply-all", sheet, offset: double.PositiveInfinity);

        var delete = await Prompt("AdminIssueDelete");
        Check(HasText(delete, "This can't be undone.") && HasText(delete, "Any copy in the issue tracker stays."),
            "delete confirms irreversible removal and explains what stays in the tracker");
        await DialogCaptures(window, host, accessibility, delete, "delete");
        var before = server.Mutations;
        await InvokeDialogAsync(delete, "Cancel");
        await Closed();
        Check(server.Mutations == before, "cancelled delete sends no request");
        delete = await Prompt("AdminIssueDelete");
        server.WriteStatus = 428;
        await InvokeDialogAsync(delete, "Delete");
        await Until(() => HasText(host, "Delete requires a current review.") && delete.IsPrimaryButtonEnabled, "delete refusal keeps dialog open");
        await Captures(window, host, accessibility, "actions-delete-refusal-toast", sheet);
        await DialogCaptures(window, host, accessibility, delete, "delete-refusal");
        server.WriteStatus = 0;
        var reviewed = server.ActionTag;
        await InvokeDialogAsync(delete, "Delete");
        await Closed();
        await Resize(window, host, 1440);
        await Until(() => page.Issue == null && page.Queue?.Rows.Count == 0 && HasText(host, "Issue deleted") && OpenCountShown(6),
            "delete closes sheet, removes row and updates badge");
        Check(server.SentTag == reviewed && server.Deleted, "confirmation sends the reviewed version");
        await Captures(window, host, accessibility, "actions-deleted", Find<FrameworkElement>(page, "AdminIssuesBody")!);
    }

    private static async Task InvokeDialogAsync(ContentDialog dialog, string label)
    {
        Button? FindAction() => Visuals(dialog).OfType<Button>().FirstOrDefault(item => item.Content?.ToString() == label);
        await Until(() => FindAction() is { IsLoaded: true, IsEnabled: true }, label + " dialog action is ready");
        var button = FindAction()!;
        ((IInvokeProvider)new ButtonAutomationPeer(button).GetPattern(PatternInterface.Invoke)).Invoke();
    }

    private static async Task DialogCaptures(Window window, Grid host, AccessibilityService accessibility, ContentDialog dialog, string state)
    {
        foreach (var scale in Scales)
        {
            accessibility.Apply(scale, "default", false, dialog);
            foreach (var width in Widths)
            {
                await Resize(window, host, width);
                var content = (FrameworkElement)dialog.Content;
                Check(content.ActualWidth > 0 && content.ActualWidth < width && content.ActualHeight < 900,
                    $"{state} dialog at {width} {scale} stays inside the viewport");
                await Capture(dialog, $"issues-actions-{state}-{width}-{scale}.png");
            }
        }
        accessibility.Apply("default", "default", false, dialog);
    }
}
