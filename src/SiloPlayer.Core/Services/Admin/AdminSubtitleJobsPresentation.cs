using System.Globalization;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Models.Admin;

namespace SiloPlayer.Core.Services.Admin;

/// <summary>Silo Server #6314, checked against official WebUI main 067d7a251cfca68019c2a482062e2e14d3495d2f.</summary>
public static class AdminSubtitleJobsPresentation
{
    public const string View = "subtitle-jobs";
    public const string Href = "/admin/insights?view=" + View;
    public const string TitleKey = "web.admin.subtitleJobs.title";
    public const string TitleEnglish = "AI subtitle jobs";

    private static readonly IReadOnlyDictionary<string, string> English = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["auto"] = "Automatic",
        ["both"] = "Transcription and translation",
        ["cancel"] = "Cancel subtitle job for {title}",
        ["cancelError"] = "Couldn’t cancel the subtitle job.",
        ["completed"] = "Completed",
        ["day"] = "Last 24 hours",
        ["empty"] = "No completed or failed jobs in this period.",
        ["failed"] = "Failed",
        ["file"] = "File {id}",
        ["historyError"] = "Couldn’t load subtitle job history.",
        ["languages"] = "Top languages by completed jobs",
        ["loadError"] = "Couldn’t load subtitle jobs.",
        ["month"] = "Last 30 days",
        ["more"] = "Show more jobs",
        ["period"] = "Time period",
        ["recent"] = "Recent jobs",
        ["requester"] = "Requested by {name}",
        ["title"] = TitleEnglish,
        ["transcribe"] = "Transcription",
        ["translate"] = "Translation",
        ["unknownRequester"] = "Unknown requester",
        ["week"] = "Last 7 days",
    };

    public static string Text(string key, string? argument = null, string? value = null)
    {
        var fallback = English[key];
        if (argument == null) return AppStrings.Get("web.admin.subtitleJobs." + key, fallback: fallback);
        return AppStrings.Get("web.admin.subtitleJobs." + key, new Dictionary<string, object?> { [argument] = value },
            fallback.Replace("{" + argument + "}", value, StringComparison.Ordinal));
    }

    public static string Number(int value) => value.ToString("N0", AppStrings.FormatCulture);

    public static bool IsHistoryEmpty(AdminSubtitleJobHistory report) =>
        report.Completed == 0 && report.Failed == 0 && report.Languages.Count == 0 && report.Recent.Count == 0;

    public static string JobTitle(AdminSubtitleJob job)
    {
        var name = string.IsNullOrEmpty(job.Title) ? Text("file", "id", job.MediaFileId) : job.Title;
        if (job.Season is not { } season || job.Episode is not { } episode) return name;
        var s = season.ToString("D2", CultureInfo.InvariantCulture);
        var e = episode.ToString("D2", CultureInfo.InvariantCulture);
        var code = AppStrings.Get("web.detail.episodeCode",
            new Dictionary<string, object?> { ["season"] = s, ["episode"] = e }, $"S{s}E{e}");
        return $"{name} · {code}";
    }

    public static string Kind(AdminSubtitleJob job) => job.Kind switch
    {
        "transcribe" or "translate" => Text(job.Kind),
        "transcribe_translate" => Text("both"),
        _ => job.Kind,
    };

    public static string Requester(AdminSubtitleJob job) =>
        string.IsNullOrEmpty(job.Requester) ? Text("unknownRequester") : Text("requester", "name", job.Requester);

    public static string Language(string language)
    {
        if (string.IsNullOrWhiteSpace(language)) return Text("auto");
        language = language.Trim();
        var english = MediaLanguageCatalog.All.FirstOrDefault(entry =>
            string.Equals(entry.Code, language, StringComparison.OrdinalIgnoreCase))?.Label;
        if (english == null)
        {
            try { english = CultureInfo.GetCultureInfo(language, predefinedOnly: true).EnglishName; }
            catch (CultureNotFoundException)
            {
                return AppStrings.Get("web.languageName.unknownTag",
                    new Dictionary<string, object?> { ["tag"] = language }, $"Unknown language ({language})");
            }
        }
        return language.Contains('-')
            ? AppStrings.Get("language." + language, fallback: english)
            : AudioTrackDisplayText.LanguageName(language, english);
    }

    public static string Status(AdminSubtitleJob job)
    {
        var status = job.Status == "pending" ? "queued" : job.Status;
        return status is "queued" or "running" or "completed" or "failed"
            ? AppStrings.Get("web.admin.common.taskStatus." + status, fallback: status)
            : status;
    }
}
