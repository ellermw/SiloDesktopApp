using System.Globalization;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Models.Downloads;

namespace SiloPlayer.Core.Services;

/// <summary>What one row of the Downloads page reads.</summary>
public sealed record DownloadRowText(
    string Title,
    string Subtitle,
    string Status,
    string Meta,
    string Detail,
    double? Progress,
    bool CanSave,
    string RemoveLabel,
    string? PosterUrl,
    string? PosterThumbhash);

/// <summary>Words for the device's download registry entries (docs/downloads-api.md sections 4 and 5).</summary>
public static class DownloadPresentation
{
    /// <summary>A finished entry stays saveable: the server keeps serving it, or prepares it again.</summary>
    public static bool CanSave(string status) => status is "ready" or "downloading" or "completed";

    /// <param name="card">The card of the entry's own title: the episode for an episode entry, else the movie.</param>
    /// <param name="series">The series card of an episode entry.</param>
    /// <param name="titlesRead">False while the titles are still being read, so a row never claims one is missing early.</param>
    /// <param name="formatDate">Formats an instant or a calendar date in the viewer's date style.</param>
    public static DownloadRowText Row(Download dl, DownloadCard? card, DownloadCard? series, bool titlesRead,
        bool saving, Func<string, string> formatDate)
    {
        var episode = !string.IsNullOrWhiteSpace(dl.EpisodeId);
        var unknown = titlesRead ? "Title unavailable" : "";
        var title = episode
            ? First(series?.Title, card?.SeriesTitle) ?? unknown
            : First(card?.Title) ?? unknown;
        // The download card cannot establish whether an episode still is safe to reveal.
        var poster = episode
            ? Picture((card?.SeriesPosterUrl, card?.SeriesPosterThumbhash), (series?.PosterUrl, series?.PosterThumbhash),
                (card?.SeasonPosterUrl, card?.SeasonPosterThumbhash))
            : Picture((card?.PosterUrl, card?.PosterThumbhash));
        var meta = new List<string>();
        if (dl.FileSize > 0) meta.Add(Size(dl.FileSize));
        meta.Add(Quality(dl.EffectiveQuality, dl.DeliveryFormat));
        if (!string.IsNullOrEmpty(dl.CreatedAt)) meta.Add(formatDate(dl.CreatedAt));
        return new DownloadRowText(title, episode ? EpisodeLine(card, formatDate) : card is { Year: > 0 } ? card.Year.ToString(CultureInfo.InvariantCulture) : "",
            Status(dl.Status, saving), string.Join(" · ", meta), Detail(dl, saving),
            !saving && dl.Status == "preparing" && dl.Preparation is { State: "running", Progress: { } progress }
                ? Math.Clamp(progress, 0, 1)
                : dl.Status is not ("preparing" or "completed") && dl.BytesSent > 0 && dl.BytesSent < dl.FileSize
                    ? (double)dl.BytesSent / dl.FileSize : null,
            CanSave(dl.Status), dl.Status == "revoked" ? "Remove" : "Delete", poster.Url, poster.Thumbhash);
    }

    private static string EpisodeLine(DownloadCard? card, Func<string, string> formatDate)
    {
        if (card == null) return "";
        // A sports league's numbers are synthetic: its air date stands where the numbers would.
        var code = EpisodeLabels.AirDate(card.EpisodeLabels, card.AirDate, _ => formatDate(card.AirDate!))
            ?? (card is { SeasonNumber: { } season, EpisodeNumber: { } number } ? $"S{season} E{number}" : "");
        return string.Join(" · ", new[] { code, EpisodeLabels.DetailTitle(code, card.EpisodeNumber, card.Title) }.Where(part => !string.IsNullOrWhiteSpace(part)));
    }

    public static string Status(string? status, bool saving) => saving ? "Downloading" : status switch
    {
        "preparing" => "Preparing",
        "ready" => "Ready",
        // The server was told a save started; this app is not saving it now.
        "downloading" => "Not finished",
        "completed" => "Downloaded",
        "failed" => "Failed",
        "revoked" => "Revoked",
        null or "" => "Unknown",
        _ => char.ToUpperInvariant(status[0]) + status[1..]
    };

    private static string Detail(Download dl, bool saving)
    {
        if (saving) return "Saving to disk…";
        return dl.Status switch
        {
            "preparing" => Preparation(dl.Preparation),
            "failed" => "Preparation failed. Remove it and download it again.",
            "revoked" => "Revoked by an administrator. Delete any saved copy, then remove it.",
            _ => ""
        };
    }

    public static string Preparation(DownloadPreparation? preparation) => preparation?.State switch
    {
        "queued" => preparation.QueuePosition is > 0 and var position
            ? $"Waiting to be prepared · number {position} in the queue"
            : "Waiting to be prepared",
        "retrying" => "An attempt failed. The server will try again.",
        "paused" => "Paused by an administrator",
        "running" => string.Join(" · ", new[]
        {
            "Preparing the file",
            preparation.Progress is { } progress ? $"{(int)Math.Floor(Math.Clamp(progress, 0, 1) * 100)}%" : null,
            preparation.RemainingSeconds is { } seconds ? Remaining(seconds) : null,
        }.Where(part => part != null)),
        _ => "Preparing the file"
    };

    private static string Remaining(int seconds)
    {
        if (seconds < 60) return "less than a minute left";
        var minutes = (int)Math.Round(seconds / 60.0, MidpointRounding.AwayFromZero);
        return minutes < 60 ? $"about {minutes} min left"
            : minutes % 60 == 0 ? $"about {minutes / 60} h left"
            : $"about {minutes / 60} h {minutes % 60} min left";
    }

    /// <summary>"Original", or the quality with how the file is made when that says more.</summary>
    public static string Quality(string effectiveQuality, string deliveryFormat)
    {
        var quality = string.IsNullOrWhiteSpace(effectiveQuality) || effectiveQuality == "original" ? "Original"
            : effectiveQuality.EndsWith("mbps", StringComparison.OrdinalIgnoreCase) ? effectiveQuality[..^4] + " Mbps"
            : effectiveQuality;
        return deliveryFormat switch
        {
            "remux" => quality + " · Remux",
            "transcode" => quality + " · Transcode",
            _ => quality
        };
    }

    public static string Size(long bytes)
    {
        var culture = AppStrings.FormatCulture;
        if (bytes >= 1_073_741_824) return (bytes / 1_073_741_824.0).ToString("F1", culture) + " GB";
        if (bytes >= 1_048_576) return (bytes / 1_048_576.0).ToString("F1", culture) + " MB";
        if (bytes >= 1024) return (bytes / 1024.0).ToString("F1", culture) + " KB";
        return bytes.ToString(culture) + " B";
    }

    private static string? First(params string?[] values) => values.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value));

    private static (string? Url, string? Thumbhash) Picture(params (string? Url, string? Thumbhash)[] candidates)
        => candidates.FirstOrDefault(candidate => !string.IsNullOrWhiteSpace(candidate.Url));
}
