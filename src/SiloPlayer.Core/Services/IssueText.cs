using System.Globalization;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Models.Catalog;
using SiloPlayer.Core.Models.Issues;

namespace SiloPlayer.Core.Services;

/// <summary>
/// Labels for issues, shared by the viewer's pages, the report dialog and notices (WebUI <c>web/src/lib/issueText.ts</c>
/// and the error texts of <c>ReportProblemDialog</c> and the issue pages). Text is in the interface language of the
/// moment it is produced; a retained view reads it again when the language changes.
/// </summary>
public static class IssueText
{
    private static readonly IReadOnlyDictionary<string, string> CategoryKeys = new Dictionary<string, string>
    {
        ["video"] = "web.issues.category.video",
        ["audio"] = "web.issues.category.audio",
        ["subtitles"] = "web.issues.category.subtitles",
        ["metadata"] = "web.issues.category.metadata",
        ["version"] = "web.issues.category.version",
        ["other"] = "web.issues.category.otherProblem",
    };

    private static readonly IReadOnlyDictionary<string, string> StatusKeys = new Dictionary<string, string>
    {
        [IssueReport.Open] = "web.issues.status.open",
        [IssueReport.Resolved] = "web.issues.status.resolved",
        [IssueReport.Dismissed] = "web.issues.status.dismissed",
    };

    /// <summary>Issue notification types (<c>ISSUE_NOTIFICATION_TYPES</c>).</summary>
    public static readonly IReadOnlyList<string> NotificationTypes = ["issue.resolved", "issue.dismissed", "issue.reply"];

    /// <summary>A category's name; one this client does not know reads as Other.</summary>
    public static string CategoryLabel(string? category) => T(CategoryKeys[IssuesApi.KnownCategory(category)]);

    /// <summary>A report's status; a status this client does not know is shown as sent.</summary>
    public static string StatusLabel(string? status) =>
        status != null && StatusKeys.TryGetValue(status, out var key) ? T(key) : status ?? "";

    /// <summary>A timeline status entry: "Resolved", "Dismissed", "Reopened", or the status it moved to.</summary>
    public static string StatusChangeText(string? statusTo) => statusTo switch
    {
        "resolved" => T("web.issues.activity.resolved"),
        "dismissed" => T("web.issues.activity.dismissed"),
        "open" => T("web.issues.activity.reopened"),
        { Length: > 0 } other => T("web.issues.activity.statusChanged", new() { ["status"] = other }),
        _ => T("web.issues.activity.updated"),
    };

    /// <summary>
    /// Who wrote a timeline entry (IssueDetail.tsx <c>authorLabel</c>): You; the admin's name, else Admin; anything else
    /// Server. Viewers never see the issue tracker: the server sends its entries as the admin's.
    /// </summary>
    public static string AuthorLabel(IssueActivityEntry entry) => AuthorLabel(entry.Author, entry.AuthorName);

    public static string AuthorLabel(string author, string? authorName) => author switch
    {
        "you" => T("web.issues.activity.author.you"),
        "admin" => authorName is { Length: > 0 } name ? name : T("web.issues.activity.author.admin"),
        _ => T("web.issues.activity.author.system"),
    };

    /// <summary>"S01E03", as the episode cards show it; null without both numbers.</summary>
    public static string? EpisodeCode(long? season, long? episode)
    {
        if (season is not { } s || episode is not { } e) return null;
        return T("web.detail.episodeCode", new()
        {
            ["season"] = s.ToString("D2", CultureInfo.InvariantCulture),
            ["episode"] = e.ToString("D2", CultureInfo.InvariantCulture),
        });
    }

    /// <summary>Where in the title the problem is: "Season 2", "S01E03 · Pilot", or null for a movie or series.</summary>
    public static string? TargetDetail(IssueTarget target)
    {
        if (target.Kind == "season" && target.SeasonNumber is { } season)
            return SeasonLabels.DisplayName(season);
        if (target.Kind == "episode")
        {
            var code = EpisodeCode(target.SeasonNumber, target.EpisodeNumber);
            var title = EpisodeLabels.DetailTitle(code, target.EpisodeNumber, target.EpisodeTitle);
            if (code != null && title != null)
                return T("web.issues.target.episodeWithTitle", new() { ["code"] = code, ["title"] = title });
            return code ?? title;
        }
        return null;
    }

    /// <summary>The title's name, or Untitled when the report kept none (a receipt).</summary>
    public static string TargetTitle(IssueTarget? target) =>
        string.IsNullOrEmpty(target?.Title) ? T("web.issues.target.untitled") : target.Title;

    /// <summary>The title with the season or episode an issue is about, such as "1917" or "1883 · S01E02 · Behind Us, a Cliff".</summary>
    public static string TargetName(IssueTarget? target)
    {
        var title = TargetTitle(target);
        return target != null && TargetDetail(target) is { } detail
            ? T("web.issues.target.titleWithDetail", new() { ["title"] = title, ["detail"] = detail })
            : title;
    }

    /// <summary>A list row's bold line: the title, or "A title you can no longer open" for a receipt (WebUI <c>IssueRow</c>).</summary>
    public static string RowTitle(IssueReport report) =>
        report.Receipt ? T("web.issues.receipt.title") : TargetTitle(report.Target);

    /// <summary>
    /// A list row's muted line: "{detail} · {category} · {date}", or "{category} · {date}" for a movie, a series or a receipt.
    /// <paramref name="date"/> is the report's creation date as the page formats it (medium date).
    /// </summary>
    public static string RowLine(IssueReport report, string date)
    {
        var category = CategoryLabel(report.Category);
        var detail = report.Receipt || report.Target == null ? null : TargetDetail(report.Target);
        return detail != null
            ? T("web.issues.list.rowDetail", new() { ["detail"] = detail, ["category"] = category, ["date"] = date })
            : T("web.issues.list.rowDetailNoTarget", new() { ["category"] = category, ["date"] = date });
    }

    /// <summary>The version a report is about: "All versions", the server's label, its resolution, or "Specific version".</summary>
    public static string VersionLabel(IssueVersion? version)
    {
        if (version == null) return T("web.issues.version.all");
        return NullIfEmpty(version.Label) ?? NullIfEmpty(version.Resolution) ?? T("web.issues.version.unnamed");
    }

    /// <summary>
    /// A version a report can name (WebUI <c>reportProblemVersions</c>): "{edition} · {quality}", or the edition, or the quality,
    /// or "Version {id}"; a part of a multi-part presentation adds " · Part {n}".
    /// </summary>
    public static string VersionChoiceLabel(string? edition, string? quality, long fileId, int? partIndex, int? partTotal)
    {
        edition = NullIfEmpty(edition?.Trim());
        quality = NullIfEmpty(quality);
        var label = edition != null && quality != null
            ? T("web.issues.version.editionQuality", new() { ["edition"] = edition, ["quality"] = quality })
            : edition ?? quality ?? T("web.detail.versions.fileIdFallback", new() { ["id"] = fileId });
        if ((partTotal ?? 0) > 1 && partIndex is { } part)
            label = T("web.issues.version.part", new() { ["label"] = label, ["part"] = part });
        return label;
    }

    /// <summary>"12:34" or "1:02:03" for a playback position, as the player clock shows it.</summary>
    public static string Position(long positionMs)
    {
        var seconds = Math.Max(0, positionMs) / 1000;
        var h = seconds / 3600;
        var m = seconds % 3600 / 60;
        var s = seconds % 60;
        return h > 0
            ? string.Create(CultureInfo.InvariantCulture, $"{h}:{m:00}:{s:00}")
            : string.Create(CultureInfo.InvariantCulture, $"{m}:{s:00}");
    }

    public static bool IsNotification(string? type) => type != null && NotificationTypes.Contains(type);

    /// <summary>
    /// The title an issue notice names, such as "Severance · S01E03" or "Severance · Season 2", or null when the
    /// recipient can no longer open it (the notice is then untitled).
    /// </summary>
    public static string? NoticeSubject(string? title, long? seasonNumber, long? episodeNumber)
    {
        if (string.IsNullOrEmpty(title)) return null;
        if (EpisodeCode(seasonNumber, episodeNumber) is { } code)
            return T("web.issues.notice.subjectEpisode", new() { ["title"] = title, ["code"] = code });
        if (seasonNumber is { } season)
            return T("web.issues.target.titleWithDetail", new() { ["title"] = title, ["detail"] = SeasonLabels.DisplayName(season) });
        return title;
    }

    /// <summary>
    /// An issue notice's title in the inbox and its toast (NotificationInbox.tsx <c>notificationTitle</c>): the subject from
    /// its reason flags, or "An issue you reported" when the recipient can no longer open the title.
    /// </summary>
    public static string NoticeTitle(Models.Notifications.AppNotification notification) =>
        NoticeSubject(notification.ReasonFlags.Title, notification.ReasonFlags.SeasonNumber, notification.ReasonFlags.EpisodeNumber)
        ?? T("web.issues.notice.untitled");

    /// <summary>The notice's second line: what happened, with the admin's words when the server sent them.</summary>
    public static string NoticeBody(string? type, string? note)
    {
        var (plain, withNote) = type switch
        {
            "issue.resolved" => ("web.issues.notice.resolved", "web.issues.notice.resolvedNote"),
            "issue.dismissed" => ("web.issues.notice.dismissed", "web.issues.notice.dismissedNote"),
            _ => ("web.issues.notice.reply", "web.issues.notice.replyNote"),
        };
        return string.IsNullOrEmpty(note) ? T(plain) : T(withNote, new() { ["note"] = note });
    }

    /// <summary>
    /// The issue target a catalog item names (<c>issueTargetOfItem</c>): the movie or series, and for a season or
    /// episode the series with its season or episode.
    /// </summary>
    public static IssueTarget TargetOfItem(MediaItemDetail item, string kind)
    {
        // A season with no series title is named by its number, not by its stored title.
        if (kind == "season" && string.IsNullOrEmpty(item.SeriesTitle) && item.SeasonNumber is { } number)
            return new IssueTarget { Kind = kind, ContentId = item.ContentId, SeasonTitleNumber = item.IsSpecials == true ? 0 : number };
        var target = new IssueTarget { Kind = kind, ContentId = item.ContentId, Title = item.Title };
        if (kind is not ("season" or "episode") || string.IsNullOrEmpty(item.SeriesTitle)) return target;
        target.Title = item.SeriesTitle;
        target.SeasonNumber = item.SeasonNumber;
        target.EpisodeNumber = item.EpisodeNumber;
        target.EpisodeTitle = kind == "episode" ? item.Title : null;
        return target;
    }

    /// <summary>
    /// Why a report was not sent: the dialog's own text for a refusal it explains (<see cref="IssuesApi.CreateRefusal"/>),
    /// otherwise the server's message, otherwise a generic line.
    /// </summary>
    public static string CreateErrorText(Exception error) => IssuesApi.CreateRefusal(error) switch
    {
        IssueCreateRefusal.Unavailable => T("web.issues.report.error.unavailable"),
        IssueCreateRefusal.Disabled => T("web.issues.report.error.disabled"),
        IssueCreateRefusal.Later => T("web.issues.report.error.later"),
        IssueCreateRefusal.Quota => T("web.issues.report.error.quota"),
        _ => ProblemMessage(error) ?? T("web.issues.report.error.generic"),
    };

    /// <summary>A refused comment, resolve or withdraw: the server's message, otherwise "couldn't do that" text.</summary>
    public static string ActionErrorText(Exception error) =>
        ProblemMessage(error) ?? T("web.issues.detail.actionFailed");

    /// <summary>A refused reopen: another open report already covers it (409), otherwise as <see cref="ActionErrorText"/>.</summary>
    public static string ReopenErrorText(Exception error) =>
        IssuesApi.IsReopenConflict(error) ? T("web.issues.detail.reopenConflict") : ActionErrorText(error);

    /// <summary>A report page that could not load: not found (no retry) or a load failure (offer Try again).</summary>
    public static string DetailLoadErrorText(Exception error) =>
        IssuesApi.IsNotFound(error) ? T("web.issues.detail.notFound") : T("web.issues.detail.loadFailed");

    /// <summary>
    /// The server's own words for a refusal, as the WebUI shows <c>error.message</c>: the problem detail, else its
    /// title, through <see cref="ApiProblemText"/> so a translated interface shows the catalog's text for the problem.
    /// Null when the server sent neither (the client's "HTTP 500" stand-in is not shown).
    /// </summary>
    public static string? ProblemMessage(Exception error) =>
        error is ApiException api && (NullIfEmpty(api.ProblemDetail?.Trim()) ?? NullIfEmpty(api.ProblemTitle?.Trim())) is { } english
            ? ApiProblemText.Display(api, english)
            : null;

    private static string? NullIfEmpty(string? value) => string.IsNullOrEmpty(value) ? null : value;

    private static string T(string key, Dictionary<string, object?>? arguments = null) => AppStrings.Get(key, arguments);
}
