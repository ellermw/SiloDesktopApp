using System.Globalization;
using System.Text.RegularExpressions;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Models.Admin;

namespace SiloPlayer.Core.Services.Admin;

/// <summary>An external metadata page for an issue's title (WebUI <c>ExternalProviderLink</c>).</summary>
public sealed record AdminIssueProviderLink(string Provider, string Id, string Href);

/// <summary>
/// The pure parts of the admin issue sheet's copy and link actions (official #5910, WebUI
/// <c>web/src/pages/admin-issues/issueSummary.ts</c>): the plain-text summary, the external provider links and the paths.
/// Text comes from the <c>web.admin.issues.summary.*</c> strings and the viewer issue labels in the interface language.
/// </summary>
public static partial class AdminIssueSummary
{
    [GeneratedRegex("^[0-9]+$")]
    private static partial Regex NumericId();

    [GeneratedRegex("^tt[0-9]+$", RegexOptions.IgnoreCase)]
    private static partial Regex ImdbId();

    /// <summary>The in-app path that opens one issue in the admin queue (<c>/admin/issues?issue=…</c>).</summary>
    public static string IssueHref(string issueId) => "/admin/issues?issue=" + Uri.EscapeDataString(issueId);

    /// <summary>The in-app path of a title's page (<c>/item/…</c>).</summary>
    public static string ItemHref(string contentId) => "/item/" + Uri.EscapeDataString(contentId);

    /// <summary>
    /// Resolves an app path against the server the admin is signed in to (the web uses the browser's origin), or returns the
    /// path as it is when there is no usable server address.
    /// </summary>
    public static string AbsoluteUrl(string path, string? serverBaseUrl)
    {
        if (!Uri.TryCreate(serverBaseUrl, UriKind.Absolute, out var origin) || origin.Scheme is not ("http" or "https")) return path;
        return Uri.TryCreate(origin, path, out var resolved) ? resolved.ToString() : path;
    }

    /// <summary>The last path component, for accessible button names.</summary>
    public static string PathBasename(string path)
    {
        var trimmed = path.Trim().TrimEnd('/', '\\');
        var slash = trimmed.LastIndexOfAny(['/', '\\']);
        if (slash < 0) return trimmed;
        var name = trimmed[(slash + 1)..];
        return name.Length > 0 ? name : trimmed;
    }

    /// <summary>"Severance (2022)", or the plain title without a year.</summary>
    public static string TitleWithYear(AdminIssueTarget target)
    {
        var title = IssueText.TargetTitle(AdminIssueQueue.ViewerTarget(target));
        return target.Year is > 0 and var year
            ? AdminIssuesText.T("web.admin.issues.sheet.titleWithYear", new { title, year = year.ToString(CultureInfo.CurrentCulture) })
            : title;
    }

    /// <summary>Validated external metadata links for an issue's target: TMDB, IMDb and TVDB, in that order.</summary>
    public static IReadOnlyList<AdminIssueProviderLink> ExternalProviderLinks(AdminIssueDetail issue)
    {
        var links = new List<AdminIssueProviderLink>();
        var ids = issue.ProviderIds;
        var episodeIds = issue.EpisodeProviderIds;
        var kind = issue.Target.Kind;

        var tmdb = Id(ids, "tmdb");
        if (tmdb != null && NumericId().IsMatch(tmdb))
            // Displayed season and episode numbers may follow TVDB or a custom order, so TV targets link to the series.
            links.Add(new("TMDB", tmdb, kind == "movie" ? $"https://www.themoviedb.org/movie/{tmdb}" : $"https://www.themoviedb.org/tv/{tmdb}"));

        var episodeImdb = kind == "episode" ? Id(episodeIds, "imdb") : null;
        var imdb = episodeImdb != null && ImdbId().IsMatch(episodeImdb) ? episodeImdb : Id(ids, "imdb");
        if (imdb != null && ImdbId().IsMatch(imdb)) links.Add(new("IMDb", imdb, $"https://www.imdb.com/title/{imdb}"));

        var episodeTvdb = kind == "episode" ? Id(episodeIds, "tvdb") : null;
        var episodeTvdbValid = episodeTvdb != null && NumericId().IsMatch(episodeTvdb);
        var tvdb = episodeTvdbValid ? episodeTvdb : Id(ids, "tvdb");
        if (tvdb != null && NumericId().IsMatch(tvdb))
        {
            var tvdbKind = episodeTvdbValid ? "episode" : kind == "movie" ? "movie" : "series";
            links.Add(new("TVDB", tvdb, $"https://thetvdb.com/dereferrer/{tvdbKind}/{tvdb}"));
        }
        return links;
    }

    private static string? Id(IReadOnlyDictionary<string, string>? ids, string key) =>
        ids != null && ids.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value) ? value.Trim() : null;

    /// <summary>Every file or folder path attached to an issue, one per line.</summary>
    public static string FormatPaths(AdminIssueDetail issue)
    {
        if (issue.Files is { Count: > 0 } files) return string.Join("\n", files.Select(file => file.FilePath));
        if (issue.FolderPaths is { Count: > 0 } folders) return string.Join("\n", folders);
        return "";
    }

    /// <summary>
    /// The plain-text summary of an issue for pasting into chat, notes, trackers or an assistant: target, metadata ids, version,
    /// file and folder paths, the reports with their playback and client details, and the comments. Reporter names are left out.
    /// <paramref name="formatDate"/> writes a date and time the way the sheet shows them.
    /// </summary>
    public static string Format(AdminIssueDetail issue, Func<DateTimeOffset, string> formatDate)
    {
        var target = AdminIssueQueue.ViewerTarget(issue.Target);
        var titled = TitleWithYear(issue.Target);
        var detail = IssueText.TargetDetail(target);
        var subject = detail != null ? AppStrings.Get("web.issues.target.titleWithDetail", new Dictionary<string, object?> { ["title"] = titled, ["detail"] = detail }) : titled;

        var lines = new List<string>
        {
            T("summary.heading", new { subject, category = IssueText.CategoryLabel(issue.Category) }),
            T("summary.status", new { status = IssueText.StatusLabel(issue.Status) }),
        };

        var providerLinks = ExternalProviderLinks(issue);
        if (providerLinks.Count > 0)
            lines.Add(T("summary.ids", new { ids = JoinList(providerLinks.Select(link => $"{link.Provider} {link.Id}")) }));

        var trackerUrl = AdminIssueSheet.TrackerLink(issue.Tracker.ExternalUrl);
        if (trackerUrl != null || !string.IsNullOrEmpty(issue.Tracker.ExternalId))
            lines.Add(T("summary.tracker", new { value = trackerUrl?.AbsoluteUri ?? issue.Tracker.ExternalId ?? "" }));

        if (issue.Target.Kind is "movie" or "episode")
            lines.Add(T("summary.version", new { version = AdminIssueQueue.VersionLabel(issue.Version) }));

        var files = issue.Files ?? [];
        if (files.Count == 1)
        {
            var only = files[0];
            var includeLabel = !string.IsNullOrEmpty(only.Label) && only.Label != issue.Version?.Label;
            var meta = FileMeta(only, includeLabel);
            lines.Add(meta.Length > 0 ? T("summary.fileWithMeta", new { path = only.FilePath, meta }) : T("summary.file", new { path = only.FilePath }));
        }
        else if (files.Count > 1)
        {
            lines.Add(T("summary.filesHeading"));
            foreach (var file in files)
            {
                var meta = FileMeta(file, includeLabel: true);
                lines.Add("- " + (meta.Length > 0 ? T("summary.fileListEntry", new { meta, path = file.FilePath }) : file.FilePath));
            }
        }

        var folders = issue.FolderPaths ?? [];
        if (folders.Count == 1) lines.Add(T("summary.folder", new { path = folders[0] }));
        else if (folders.Count > 1)
        {
            lines.Add(T("summary.foldersHeading"));
            lines.AddRange(folders.Select(folder => "- " + folder));
        }

        if (!string.IsNullOrEmpty(issue.ResolutionNote)) lines.Add(T("summary.note", new { note = issue.ResolutionNote }));

        if (issue.Reports.Count > 0)
        {
            lines.Add("");
            lines.Add(T("summary.reportsHeading", new { count = issue.Reports.Count }));
            foreach (var report in issue.Reports)
            {
                var date = formatDate(report.CreatedAt);
                lines.Add("- " + (report.PositionMs is { } position
                    ? T("sheet.reportedAtPosition", new { date, position = IssueText.Position(position) }) : date));
                var description = report.Description.Trim();
                if (description.Length > 0) lines.Add(IndentLines(description));
                if (report.PlaybackContext is { } playback && CompactPlayback(playback) is { Length: > 0 } playbackDetails)
                    lines.Add("  " + T("summary.playback", new { details = playbackDetails }));
                if (CompactObservations(report) is { Length: > 0 } observations)
                    lines.Add("  " + T("summary.observations", new { details = observations }));
            }
        }

        var comments = issue.Activity.Where(entry => entry.Kind == "comment" && entry.Body.Trim().Length > 0).ToArray();
        if (comments.Length > 0)
        {
            lines.Add("");
            lines.Add(T("summary.commentsHeading"));
            foreach (var entry in comments)
                lines.Add("- " + T("summary.commentEntry", new { author = CommentAuthor(entry), date = formatDate(entry.CreatedAt), body = entry.Body.Trim() }));
        }
        return string.Join("\n", lines);
    }

    private static string FileMeta(AdminIssueFile file, bool includeLabel)
    {
        var parts = new List<string>();
        if (!string.IsNullOrEmpty(file.LibraryName)) parts.Add(file.LibraryName);
        if (includeLabel && !string.IsNullOrEmpty(file.Label)) parts.Add(file.Label);
        if (file.FileSize is > 0) parts.Add(AdminPreparationPresentation.FormatFileSize(file.FileSize));
        if (!file.Present) parts.Add(T("sheet.fileMissing"));
        return JoinList(parts);
    }

    private static string CompactPlayback(AdminIssuePlayback playback)
    {
        var parts = new List<string>();
        if (!string.IsNullOrEmpty(playback.PlayMethod))
            parts.Add(playback.PlayMethod + (playback.AdaptationReasons.Count > 0 ? $" ({JoinList(playback.AdaptationReasons)})" : ""));
        var client = string.Join(" ", new[] { playback.ClientName, playback.ClientVersion }.Where(part => !string.IsNullOrEmpty(part)));
        if (client.Length > 0) parts.Add(client);
        if (!string.IsNullOrEmpty(playback.DevicePlatform)) parts.Add(playback.DevicePlatform);
        var target = string.Join(" ", new[] { playback.TargetResolution, playback.TargetVideoCodec }.Where(part => !string.IsNullOrEmpty(part)));
        if (target.Length > 0) parts.Add(target);
        if (playback.AudioTrackIndex is { } track) parts.Add($"{T("playback.audioTrack")} {AdminText.FormatNumber(track)}");
        if (playback.Subtitle is { } subtitle &&
            AdminPlaybackHistoryPresentation.FormatSessionSubtitle(subtitle.Language, subtitle.Codec, subtitle.Format) is { Length: > 0 } text)
            parts.Add($"{AdminPlaybackAuditText.T("web.admin.history.detail.row.subtitles")} {text}");
        return JoinList(parts);
    }

    private static string CompactObservations(AdminIssueReport report)
    {
        if (report.ClientObservations is not { } observations) return "";
        var parts = new List<string>();
        if (observations.SubtitleDelayMs is { } ms) parts.Add($"{T("observations.subtitleDelay")} {T("observations.ms", new { ms })}");
        if (observations.DroppedFrames is { } frames) parts.Add($"{T("observations.droppedFrames")} {AdminText.FormatNumber(frames)}");
        if (!string.IsNullOrEmpty(observations.DecodeEngine)) parts.Add($"{T("observations.decodeEngine")} {observations.DecodeEngine}");
        return JoinList(parts);
    }

    private static string CommentAuthor(AdminIssueActivity entry) => entry.Author switch
    {
        "reporter" => T("activity.reporter"),
        "admin" => IssueText.AuthorLabel("admin", null),
        "tracker" => T("activity.tracker"),
        _ => IssueText.AuthorLabel("system", null),
    };

    private static string IndentLines(string text) => string.Join("\n", text.Split('\n').Select(line => "  " + line));

    /// <summary>WebUI <c>joinList</c>: a unit list, which English writes "a, b, c".</summary>
    private static string JoinList(IEnumerable<string> items) => string.Join(", ", items);

    private static string T(string key, object? values = null) => AdminIssuesText.T("web.admin.issues." + key, values);
}
