using System.Globalization;
using SiloPlayer.Core.Localization;

namespace SiloPlayer.Core.Services;

/// <summary>Episode identity for the viewer and for shared Watch Together subtitles.</summary>
public static class EpisodeLabels
{
    public static bool UsesAirDate(string? mode) => mode == "air_date";

    /// <summary>
    /// An episode's own title, or null when it has none or only the English default the server stores for an untitled
    /// episode ("Episode N"). Anything without an episode number, such as a movie, keeps its title. Display only: stored
    /// titles, edit fields and everything sent to the server stay as they are.
    /// </summary>
    public static string? OwnTitle(long? episodeNumber, string? title)
    {
        var trimmed = title?.Trim();
        return string.IsNullOrEmpty(trimmed)
            || episodeNumber is { } number && trimmed == "Episode " + number.ToString(CultureInfo.InvariantCulture) ? null : trimmed;
    }

    /// <summary>An episode's own title, or "Episode 2" in the viewer's language when it has none; empty when it has neither.</summary>
    public static string Name(long? episodeNumber, string? title)
        => OwnTitle(episodeNumber, title) ?? (episodeNumber is { } number
            ? AppStrings.Get("web.detail.episodes.numbered", new Dictionary<string, object?> { ["episode"] = number }, $"Episode {number}")
            : "");

    /// <summary>Only omit a numbered name when the detail line already identifies the episode by code or date.</summary>
    public static string? DetailTitle(string? label, long? episodeNumber, string? title)
        => !string.IsNullOrWhiteSpace(label) ? OwnTitle(episodeNumber, title)
            : Name(episodeNumber, title) is { Length: > 0 } name ? name : null;

    /// <summary>What a title of any kind is called on screen: an episode by <see cref="Name"/>, anything else as stored.</summary>
    public static string DisplayTitle(string? type, long? episodeNumber, string? title)
        => string.Equals(type, "episode", StringComparison.OrdinalIgnoreCase) ? Name(episodeNumber, title) : title ?? "";

    public static string? AirDate(string? mode, string? airDate, Func<DateTime, string> formatDate)
        => ParseAirDate(mode, airDate) is { } day ? formatDate(day) : null;

    public static string Label(string? mode, string? airDate, int season, int episode, Func<DateTime, string> formatDate)
        => AirDate(mode, airDate, formatDate) ?? Code(season, episode);

    public static string Code(long season, long episode) => AppStrings.Get("web.detail.episodeCode",
        new Dictionary<string, object?>
        {
            ["season"] = season.ToString("D2", CultureInfo.InvariantCulture),
            ["episode"] = episode.ToString("D2", CultureInfo.InvariantCulture)
        }, $"S{season:D2}E{episode:D2}");

    public static string WithTitle(string dateLabel, string? title)
        => string.IsNullOrEmpty(title) ? dateLabel : $"{dateLabel} •\u00a0{title}";

    public static string PartySubtitle(string? mode, string? airDate, int season, int episode, long? episodeNumberEnd = null)
        => ParseAirDate(mode, airDate) is { } day
            ? day.ToString("MMM d, yyyy", CultureInfo.GetCultureInfo("en-US"))
            : EpisodeRange.End(episode, episodeNumberEnd) is { } end
                ? FormattableString.Invariant($"S{season} E{episode}–E{end}")
                : FormattableString.Invariant($"S{season} E{episode}");

    internal static DateTime? ParseAirDate(string? mode, string? value)
        => UsesAirDate(mode) && DateTime.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture,
            DateTimeStyles.None, out var day) ? day : null;
}
