using CommunityToolkit.Mvvm.ComponentModel;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Models.Issues;
using SiloPlayer.Core.Services;

namespace SiloPlayer.ViewModels;

/// <summary>A version a report can name.</summary>
public sealed record ReportIssueVersion(string FileId, string Label);

/// <summary>What the player knows about the playback a report comes from (the player's report, W06).</summary>
public sealed record ReportIssuePlayback(string SessionId, double PositionMs, string? FileId, IssueClientObservations? Observations);

/// <summary>How far the dialog's fresh status read has come.</summary>
public enum ReportIssueStatusState { Loading, Ready, Failed }

/// <summary>
/// "Report an issue" for a movie, series, season or episode (WebUI <c>components/issues/ReportProblemDialog.tsx</c> at bc17dc056),
/// from its page or from the player. Each opening is a new report: the status is read fresh, nothing is chosen, and a
/// retry of the same report keeps its <c>submission_id</c> so a retry after a lost answer finds the report the first try
/// made. Free of WinUI so its rules are unit tested.
/// </summary>
public sealed partial class ReportIssueViewModel : ObservableObject
{
    /// <summary>The version picker's "All versions" value.</summary>
    public const string AllVersions = "all";

    private readonly IssuesApi _api;
    private readonly IssueStatusStore _status;
    private readonly Func<string> _newSubmissionId;
    private (string Id, string Fingerprint)? _submission;
    private ApiIdentityContext _owner;

    public ReportIssueViewModel(IssuesApi api, IssueStatusStore status, string kind, string contentId, IssueTarget? subject,
        IReadOnlyList<ReportIssueVersion>? versions = null, string? defaultFileId = null, ReportIssuePlayback? playback = null,
        Func<string>? newSubmissionId = null)
    {
        _api = api;
        _status = status;
        _newSubmissionId = newSubmissionId ?? IssuesApi.NewSubmissionId;
        _owner = api.CaptureIdentityContext();
        Kind = kind;
        ContentId = contentId;
        Subject = subject;
        Versions = versions ?? [];
        Playback = playback;
        _fileId = defaultFileId != null && Versions.Any(version => version.FileId == defaultFileId) ? defaultFileId : AllVersions;
        Categories = UniqueCategories(status.Current?.Categories ?? []);
    }

    public string Kind { get; }
    public string ContentId { get; }
    public IssueTarget? Subject { get; }
    public IReadOnlyList<ReportIssueVersion> Versions { get; }
    public ReportIssuePlayback? Playback { get; }

    /// <summary>The server's categories in display order, unknown ones folded into Other, each once.</summary>
    [ObservableProperty] private IReadOnlyList<string> _categories;
    [ObservableProperty] private string? _category;
    [ObservableProperty] private string _description = "";
    [ObservableProperty] private string _fileId;
    [ObservableProperty] private bool _isSending;
    [ObservableProperty] private ReportIssueStatusState _statusState = ReportIssueStatusState.Loading;
    [ObservableProperty] private Exception? _statusError;
    [ObservableProperty] private bool _sharedWithTracker;
    /// <summary>Why the last send was refused (the dialog's red line), or null.</summary>
    [ObservableProperty] private string? _error;
    /// <summary>The report the server made; the dialog then thanks the viewer.</summary>
    [ObservableProperty] private IssueReport? _created;

    /// <summary>A version picker only for a movie or episode with two or more versions, and never from the player.</summary>
    public bool ShowVersionPicker => Playback == null && Kind is "movie" or "episode" && Versions.Count > 1;

    public bool NeedsDescription => Category == "other" && Description.Trim().Length == 0;

    public bool TooLong => Description.Length > IssuesApi.DescriptionMax;

    /// <summary>
    /// Send needs a category, a description under Other, at most 2000 characters, nothing already sending, and a status
    /// read in this opening (what the dialog says about the tracker must match where the report goes).
    /// </summary>
    public bool CanSubmit => Category != null && !NeedsDescription && !TooLong && !IsSending && StatusState == ReportIssueStatusState.Ready;

    public string NoteLabelKey => Category == "other" ? "web.issues.report.noteLabelRequired" : "web.issues.report.noteLabel";

    public string DescriptionKey => SharedWithTracker ? "web.issues.report.descriptionTracker" : "web.issues.report.description";

    /// <summary>The bold subject line, or null without a subject; from the player it adds "· at 12:34".</summary>
    public string? SubjectText => Subject == null ? null : Playback is { } playback
        ? AppStrings.Get("web.issues.report.subjectAtPosition", new Dictionary<string, object?>
        {
            ["subject"] = IssueText.TargetName(Subject), ["position"] = IssueText.Position((long)playback.PositionMs),
        })
        : IssueText.TargetName(Subject);

    /// <summary>Reads the status afresh, as the WebUI does each time the form opens. A failure offers Try again.</summary>
    public async Task OpenAsync(CancellationToken ct = default)
    {
        StatusState = ReportIssueStatusState.Loading;
        StatusError = null;
        try
        {
            var status = await _status.GetFreshAsync(ct);
            SharedWithTracker = status.SharedWithTracker;
            Categories = UniqueCategories(status.Categories);
            StatusState = ReportIssueStatusState.Ready;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception error)
        {
            StatusError = error;
            StatusState = ReportIssueStatusState.Failed;
        }
    }

    /// <summary>The body this report sends, without its <c>submission_id</c> (WebUI <c>submit</c>).</summary>
    public IssueReportCreateBody BuildBody()
    {
        var trimmed = Description.Trim();
        var body = new IssueReportCreateBody
        {
            Target = new IssueTargetRef { Kind = Kind, ContentId = ContentId },
            Category = Category ?? "",
            Description = trimmed.Length > 0 ? trimmed : null,
        };
        if (Playback is { } playback)
        {
            body.PlaybackSessionId = playback.SessionId;
            body.PositionMs = (long)Math.Max(0, Math.Round(playback.PositionMs));
            body.MediaFileId = string.IsNullOrEmpty(playback.FileId) ? null : playback.FileId;
            body.ClientObservations = Observations(playback.Observations);
        }
        else if (ShowVersionPicker && FileId != AllVersions)
            body.MediaFileId = FileId;
        return body;
    }

    /// <summary>
    /// Sends the report. The same report keeps its <c>submission_id</c> across retries; any change starts a new submission.
    /// A refusal is shown in the dialog (<see cref="Error"/>); success switches it to the thanks (<see cref="Created"/>).
    /// </summary>
    public async Task SubmitAsync()
    {
        if (!CanSubmit) return;
        var body = BuildBody();
        var fingerprint = System.Text.Json.JsonSerializer.Serialize(body);
        if (_submission is not { } submission || submission.Fingerprint != fingerprint)
            _submission = submission = (_newSubmissionId(), fingerprint);
        body.SubmissionId = submission.Id;
        IsSending = true;
        Error = null;
        try { Created = await _api.CreateAsync(body, _owner); }
        catch (OperationCanceledException) when (!_api.IsCurrentIdentityContext(_owner)) { }
        catch (Exception error) { Error = IssueText.CreateErrorText(error); }
        finally { IsSending = false; }
    }

    private static IssueClientObservations? Observations(IssueClientObservations? observations)
    {
        if (observations == null) return null;
        var kept = new IssueClientObservations
        {
            SubtitleDelayMs = observations.SubtitleDelayMs,
            DroppedFrames = observations.DroppedFrames,
            DecodeEngine = string.IsNullOrEmpty(observations.DecodeEngine) ? null : observations.DecodeEngine,
        };
        return kept.SubtitleDelayMs == null && kept.DroppedFrames == null && kept.DecodeEngine == null ? null : kept;
    }

    private static IReadOnlyList<string> UniqueCategories(IEnumerable<string> categories)
    {
        var unique = new List<string>();
        foreach (var category in categories)
        {
            var known = IssuesApi.KnownCategory(category);
            if (!unique.Contains(known)) unique.Add(known);
        }
        return unique;
    }

    partial void OnCategoryChanged(string? value) => Changed();
    partial void OnDescriptionChanged(string value) => Changed();
    partial void OnIsSendingChanged(bool value) => Changed();
    partial void OnStatusStateChanged(ReportIssueStatusState value) => Changed();
    partial void OnSharedWithTrackerChanged(bool value) => OnPropertyChanged(nameof(DescriptionKey));

    private void Changed()
    {
        OnPropertyChanged(nameof(NeedsDescription));
        OnPropertyChanged(nameof(TooLong));
        OnPropertyChanged(nameof(CanSubmit));
        OnPropertyChanged(nameof(NoteLabelKey));
    }
}
