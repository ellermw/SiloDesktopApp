using SiloPlayer.Core.Api;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Models.Admin;
using SiloPlayer.Core.Services;

namespace SiloPlayer.Core.Services.Admin;

public sealed partial class AdminIssueSheet : IDisposable
{
    private readonly AdminIssuesApi _api;
    private readonly MonitorAuthorityLease _owner;
    private readonly string _id;
    private CancellationTokenSource? _read;
    private bool _disposed;
    public event Action? Changed;
    public AdminIssueDetail? Detail { get; private set; }
    public string? Error { get; private set; }
    public bool Loading { get; private set; } = true;
    public bool IsCurrent => !_disposed && _owner.IsCurrent;

    public AdminIssueSheet(AdminIssuesApi api, MonitorAuthorityLease owner, string id)
    {
        _api = api;
        _owner = owner;
        _id = id;
    }

    public async Task RefreshAsync()
    {
        if (!IsCurrent) return;
        _read?.Cancel();
        using var read = CancellationTokenSource.CreateLinkedTokenSource(_owner.Token);
        _read = read;
        Loading = true;
        Error = null;
        try
        {
            var issue = await _api.GetIssueAsync(_owner, _id, read.Token);
            if (Current(read))
            {
                Detail = issue.Id == _id ? issue : null;
                if (Detail == null) Error = T("sheet.loadFailed");
            }
        }
        catch (Exception error)
        {
            if (!Current(read)) return;
            if (error is ApiException { StatusCode: 404 }) Detail = null;
            Error = error switch
            {
                ApiException { StatusCode: 404 } => T("sheet.notFound"),
                ApiException problem => ApiProblemText.Display(problem),
                _ => T("sheet.loadFailed"),
            };
        }
        finally
        {
            if (ReferenceEquals(_read, read))
            {
                _read = null;
                Loading = false;
                if (IsCurrent) Changed?.Invoke();
            }
        }
    }

    private bool Current(CancellationTokenSource read) => IsCurrent && ReferenceEquals(_read, read) && !read.IsCancellationRequested;

    public static Uri? TrackerLink(string? value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var link) && link.Scheme is "http" or "https" && link.Host.Length > 0 ? link : null;

    public static IReadOnlyList<(string Label, string Value)> PlaybackFacts(AdminIssuePlayback playback) => Present(
        (T("playback.playMethod"), playback.PlayMethod),
        (T("playback.client"), AdminActivityPresentation.ClientVersionLabel(playback.ClientName, playback.ClientVersion, playback.ClientBuild)),
        (T("playback.platform"), playback.DevicePlatform),
        (T("playback.videoDecision"), playback.VideoDecision),
        (T("playback.audioDecision"), playback.AudioDecision),
        (T("playback.targetVideo"), playback.TargetVideoCodec),
        (T("playback.targetAudio"), playback.TargetAudioCodec),
        (T("playback.targetResolution"), playback.TargetResolution),
        (T("playback.targetBitrate"), playback.TargetBitrateKbps is { } kbps && kbps != 0 ? T("playback.kbps", new { kbps }) : null),
        (T("playback.container"), playback.OutputContainer),
        (T("playback.protocol"), playback.OutputProtocol),
        (T("playback.hardwareAccel"), playback.HardwareAccel),
        (T("playback.toneMap"), playback.ToneMapMode),
        (AdminPlaybackAuditText.T("web.admin.history.detail.row.subtitles"), playback.Subtitle is { } subtitle
            ? AdminPlaybackHistoryPresentation.FormatSessionSubtitle(subtitle.Language, subtitle.Codec, subtitle.Format) : null),
        (T("playback.audioTrack"), playback.AudioTrackIndex is { } audio ? AdminText.FormatNumber(audio) : null),
        (T("playback.adaptation"), string.Join(", ", playback.AdaptationReasons)),
        (T("playback.endReason"), playback.EndReason),
        (T("playback.planId"), playback.PlanId),
        (T("playback.session"), playback.SessionId));

    public static IReadOnlyList<(string Label, string Value)> ClientFacts(AdminIssueClientObservations observations) => Present(
        (T("observations.subtitleDelay"), observations.SubtitleDelayMs is { } ms ? T("observations.ms", new { ms }) : null),
        (T("observations.droppedFrames"), observations.DroppedFrames is { } frames ? AdminText.FormatNumber(frames) : null),
        (T("observations.decodeEngine"), observations.DecodeEngine));

    public static string Author(AdminIssueDetail issue, AdminIssueActivity entry) => entry.Author switch
    {
        "reporter" => AdminIssueQueue.NonEmpty(entry.AuthorName) ?? ReporterName(issue, entry.ReportId),
        "admin" => IssueText.AuthorLabel(entry.Author, entry.AuthorName),
        // Official #5828: a tracker message is by the connection that relayed it; entries without a name keep the generic text.
        "tracker" => AdminIssueQueue.NonEmpty(entry.AuthorName) ?? T("activity.tracker"),
        _ => IssueText.AuthorLabel("system", null),
    };

    /// <summary>
    /// Official #5828 <c>RELAY_STATE_LABELS</c>: whether a comment shared with the tracker reached it. Null when it was never shared, or for a state
    /// this client does not know.
    /// </summary>
    public static string? RelayStateLabel(AdminIssueActivity entry) => entry.RelayState switch
    {
        "pending" or "sent" or "failed" or "canceled" => T("relay." + entry.RelayState),
        _ => null,
    };

    public static string Audience(AdminIssueDetail issue, AdminIssueActivity entry) => entry.Audience switch
    {
        "reporters" => T("audience.everyone"),
        "report" => T("audience.oneReporter", new { name = ReporterName(issue, entry.ReportId) }),
        _ => T("audience.admins"),
    };

    private static string ReporterName(AdminIssueDetail issue, string? reportId) =>
        issue.Reports.FirstOrDefault(report => report.Id == reportId)?.ReporterName ?? T("activity.reporter");

    private static IReadOnlyList<(string Label, string Value)> Present(params (string Label, string? Value)[] facts) =>
        facts.Where(fact => HasText(fact.Value)).Select(fact => (fact.Label, fact.Value!)).ToArray();

    private static bool HasText(string? value) => !string.IsNullOrEmpty(value);
    private static string T(string key, object? values = null) => AdminIssuesText.T("web.admin.issues." + key, values);

    public void Dispose()
    {
        _disposed = true;
        _read?.Cancel();
        _read = null;
    }
}
