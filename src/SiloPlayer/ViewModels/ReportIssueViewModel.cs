using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Models.Issues;
using SiloPlayer.Core.Models.Playback;
using SiloPlayer.Core.Services;

namespace SiloPlayer.ViewModels;

/// <summary>What the player knows about the playback a report comes from (the player's report, W06).</summary>
public sealed record ReportIssuePlayback(string SessionId, double PositionMs, string? FileId, IssueClientObservations? Observations);

/// <summary>How far the dialog's fresh status read has come.</summary>
public enum ReportIssueStatusState { Loading, Ready, Failed, Unavailable }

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
    private readonly ApiIdentityContext _owner;

    public ReportIssueViewModel(IssuesApi api, IssueStatusStore status, string kind, string contentId, IssueTarget? subject,
        IReadOnlyList<FileVersion>? versions = null, string? defaultFileId = null, ReportIssuePlayback? playback = null,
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
        _fileId = defaultFileId != null && Versions.Any(version => VersionId(version) == defaultFileId) ? defaultFileId : AllVersions;
        var cached = status.Current;
        _categories = UniqueCategories(cached?.Categories ?? []);
        // Who can read the report is not taken from an earlier read (official #5908): it waits for this opening's own read.
    }

    public string Kind { get; }
    public string ContentId { get; }
    public IssueTarget? Subject { get; }
    public IReadOnlyList<FileVersion> Versions { get; }
    public ReportIssuePlayback? Playback { get; }
    internal IssueStatusStore StatusStore => _status;
    internal bool IsCurrentOwner => _api.IsCurrentIdentityContext(_owner);
    internal static string VersionId(FileVersion version) => version.FileId.ToString(CultureInfo.InvariantCulture);

    /// <summary>The server's categories in display order, unknown ones folded into Other, each once.</summary>
    [ObservableProperty] private IReadOnlyList<string> _categories;
    [ObservableProperty] private string? _category;
    [ObservableProperty] private string _description = "";
    [ObservableProperty] private string _fileId;
    [ObservableProperty] private bool _isSending;
    [ObservableProperty] private ReportIssueStatusState _statusState = ReportIssueStatusState.Loading;
    [ObservableProperty] private Exception? _statusError;
    [ObservableProperty] private bool? _sharedWithTracker;
    [ObservableProperty] private string? _unavailableKey;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(Error))] private Exception? _sendError;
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
    public bool CanSubmit => !IsSending && Created == null && IsCurrentOwner && HasSendableDraft;

    private bool HasSendableDraft => StatusState == ReportIssueStatusState.Ready && Category is { } category &&
        Categories.Contains(category) && !NeedsDescription && !TooLong;

    public string NoteLabelKey => Category == "other" ? "web.issues.report.noteLabelRequired" : "web.issues.report.noteLabel";

    public string? DescriptionKey => SharedWithTracker switch
    {
        true => "web.issues.report.descriptionTracker",
        false => "web.issues.report.description",
        _ => null,
    };

    /// <summary>Why the last send was refused, localized when the dialog renders.</summary>
    public string? Error => SendError is { } error ? IssueText.CreateErrorText(error) : null;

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
        if (ct.IsCancellationRequested || !IsCurrentOwner || IsSending) return;
        SharedWithTracker = null;
        StatusState = ReportIssueStatusState.Loading;
        await RefreshStatusAsync(ct);
    }

    private async Task<bool> RefreshStatusAsync(CancellationToken ct)
    {
        StatusError = null;
        try
        {
            await _status.GetFreshAsync(ct);
            if (ct.IsCancellationRequested || !IsCurrentOwner) return false;
            // Another reader may already have published a newer policy than the completed GET.
            ApplyStatus(_status.Current);
            return StatusState == ReportIssueStatusState.Ready;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested || !IsCurrentOwner) { return false; }
        catch (Exception error)
        {
            // A read that failed takes the sentence about who can read the report away: the last answer may be out of date.
            SharedWithTracker = null;
            StatusError = error;
            StatusState = ReportIssueStatusState.Failed;
            return false;
        }
    }

    /// <summary>Follows a shared status change on the dialog's dispatcher, without authorizing a failed open.</summary>
    internal void FollowStatus()
    {
        if (!IsCurrentOwner || IsSending || Created != null) return;
        var known = _status.Current;
        // While this opening has no read of its own (loading, or failed), another reader's answer does not say who can read the report.
        if (StatusState is ReportIssueStatusState.Ready or ReportIssueStatusState.Unavailable) ApplyStatus(known);
    }

    private void ApplyStatus(IssueFeatureStatus? status)
    {
        SharedWithTracker = status?.SharedWithTracker;
        if (status == null)
        {
            StatusState = ReportIssueStatusState.Failed;
            return;
        }

        UnavailableKey = status.CanReport ? null : status.State == IssueFeatureStatus.Disabled
            ? "web.issues.report.error.disabled" : "web.issues.report.error.notAllowed";
        var categories = UniqueCategories(status.Categories);
        if (!Categories.SequenceEqual(categories)) Categories = categories;
        if (Category is { } selected && !Categories.Contains(selected)) Category = null;
        StatusState = status.CanReport ? ReportIssueStatusState.Ready : ReportIssueStatusState.Unavailable;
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
    public async Task SubmitAsync(CancellationToken ct = default)
    {
        if (ct.IsCancellationRequested || !CanSubmit) return;
        var confirmedAudience = SharedWithTracker;
        IsSending = true;
        SendError = null;
        try
        {
            // If the audience has changed, show it and leave the draft for another explicit Send.
            if (!await RefreshStatusAsync(ct) || confirmedAudience != SharedWithTracker || !HasSendableDraft ||
                ct.IsCancellationRequested || !IsCurrentOwner) return;
            var body = BuildBody();
            var fingerprint = System.Text.Json.JsonSerializer.Serialize(body);
            if (_submission is not { } submission || submission.Fingerprint != fingerprint)
                _submission = submission = (_newSubmissionId(), fingerprint);
            body.SubmissionId = submission.Id;
            var created = await _api.CreateAsync(body, _owner, ct);
            if (!ct.IsCancellationRequested && IsCurrentOwner) Created = created;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested || !IsCurrentOwner) { }
        catch (Exception error)
        {
            if (!ct.IsCancellationRequested && IsCurrentOwner) SendError = error;
        }
        finally
        {
            IsSending = false;
            if (!ct.IsCancellationRequested) FollowStatus();
        }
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
    partial void OnCategoriesChanged(IReadOnlyList<string> value) => OnPropertyChanged(nameof(CanSubmit));
    partial void OnDescriptionChanged(string value) => Changed();
    partial void OnIsSendingChanged(bool value) => Changed();
    partial void OnStatusStateChanged(ReportIssueStatusState value) => Changed();
    partial void OnSharedWithTrackerChanged(bool? value) => OnPropertyChanged(nameof(DescriptionKey));

    private void Changed()
    {
        OnPropertyChanged(nameof(NeedsDescription));
        OnPropertyChanged(nameof(TooLong));
        OnPropertyChanged(nameof(CanSubmit));
        OnPropertyChanged(nameof(NoteLabelKey));
    }
}
