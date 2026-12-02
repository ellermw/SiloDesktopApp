using SiloPlayer.Core.Models.Issues;

namespace SiloPlayer.Core.Services;

/// <summary>
/// The rules of "Report an issue" in the player (official #5579 at bc17dc056: <c>playback/WatchIssueReport.tsx</c>,
/// <c>player/components/VideoPlayer.tsx</c> <c>handleReportProblem</c>, <c>pages/watchRouteHelpers.ts</c> <c>reportKind</c>):
/// when the More menu offers it, what the report says about the playback, and the pause it makes. Free of WinUI and
/// mpv so the rules are unit tested; the player passes in what it read.
/// </summary>
public static class PlayerIssueReport
{
    /// <summary>The contract's limits for <c>IssueClientObservations</c> (contracts/api/v2/openapi.json).</summary>
    public const long SubtitleDelayLimitMs = 600_000;
    public const int DecodeEngineMax = 64;

    /// <summary>
    /// Whether the More menu offers "Report an issue": a movie or episode (never an extra, trailer or audiobook) played
    /// in a server session, by this desktop's own account (not as a SiloCast receiver), while the reporting status says
    /// this viewer can report (a server without the feature says it cannot).
    /// </summary>
    public static bool Offered(string? itemType, string? sessionId, bool remoteAuthority, bool canReport)
        => ReportKind(itemType) != null && !string.IsNullOrEmpty(sessionId) && !remoteAuthority && canReport;

    /// <summary>The report's target kind for what is playing (<c>reportKind</c>): movie or episode, otherwise null.</summary>
    public static string? ReportKind(string? itemType) => itemType switch
    {
        "movie" => "movie",
        "episode" => "episode",
        _ => null,
    };

    /// <summary>
    /// The subject line's target (<c>WatchIssueReport</c>): the movie, or for an episode its series with the season,
    /// episode and episode title. An episode without a series title is named by its own title.
    /// </summary>
    public static IssueTarget Subject(string kind, string contentId, string? title, string? seriesTitle, int? season, int? episode)
    {
        var target = new IssueTarget { Kind = kind, ContentId = contentId, Title = title };
        if (kind != "episode" || string.IsNullOrEmpty(seriesTitle)) return target;
        target.Title = seriesTitle;
        target.SeasonNumber = season;
        target.EpisodeNumber = episode;
        target.EpisodeTitle = string.IsNullOrEmpty(title) ? null : title;
        return target;
    }

    /// <summary>
    /// <c>decode_engine</c> is a free string of at most 64 characters: "mpv", or "mpv:&lt;decoder&gt;" while mpv's
    /// <c>hwdec-current</c> names a hardware decoder (for example "mpv:d3d11va"). Empty and "no" mean software decoding.
    /// </summary>
    public static string DecodeEngine(string? hwdecCurrent)
    {
        var decoder = hwdecCurrent?.Trim();
        var engine = string.IsNullOrEmpty(decoder) || decoder == "no" ? "mpv" : "mpv:" + decoder;
        return engine.Length > DecodeEngineMax ? engine[..DecodeEngineMax] : engine;
    }

    /// <summary>
    /// What the player observed: mpv's <c>sub-delay</c> (seconds) as <c>subtitle_delay_ms</c> only when not zero and
    /// within the contract's ±600000, mpv's <c>frame-drop-count</c> (frames the video output dropped) as
    /// <c>dropped_frames</c> when known, and <see cref="DecodeEngine"/>.
    /// </summary>
    public static IssueClientObservations Observations(double? subDelaySeconds, long? frameDropCount, string? hwdecCurrent)
    {
        long? delay = null;
        if (subDelaySeconds is { } seconds && double.IsFinite(seconds))
        {
            var ms = (long)Math.Round(seconds * 1000, MidpointRounding.AwayFromZero);
            if (ms != 0) delay = Math.Clamp(ms, -SubtitleDelayLimitMs, SubtitleDelayLimitMs);
        }
        return new IssueClientObservations
        {
            SubtitleDelayMs = delay,
            DroppedFrames = frameDropCount is >= 0 ? frameDropCount : null,
            DecodeEngine = DecodeEngine(hwdecCurrent),
        };
    }

    /// <summary>
    /// Opening the report pauses playback when it is playing and the viewer is not in a watch party (pausing there would
    /// pause everyone). Returns whether the report paused it.
    /// </summary>
    public static bool PauseForReport(bool paused, bool inWatchParty, Action pause)
    {
        if (paused || inWatchParty) return false;
        pause();
        return true;
    }

    /// <summary>
    /// Closing the report resumes playback only when the report paused it, the same playback is still loaded and still
    /// paused, and the viewer did not choose "View issue" (the player then closes to open the issue, as the WebUI leaves the watch route).
    /// Returns whether it resumed.
    /// </summary>
    public static bool ResumeAfterReport(bool pausedByReport, bool viewIssue, bool samePlayback, bool stillPaused, Action resume)
    {
        if (!pausedByReport || viewIssue || !samePlayback || !stillPaused) return false;
        resume();
        return true;
    }
}
