using SiloPlayer.Core.Models.Notifications;

namespace SiloPlayer.Core.Services;

public sealed record NotificationDestination(string? ContentId, string? MediaType, int? TmdbId);

public static class NotificationNavigation
{
    /// <summary>A webhook or plugin destination was turned off after repeated failed deliveries; the notice leads to notification settings, where it is fixed.</summary>
    public static bool IsDestinationDisabledNotice(AppNotification notification)
        => notification.Type is "webhook.auto_disabled" or "plugin_destination.auto_disabled";

    /// <summary>
    /// An issue notice (issue.resolved, issue.dismissed, issue.reply) opens the issue, titled or not (NotificationInbox.tsx
    /// <c>notificationHref</c> at bc17dc056). It is recognised before the episode and series rule: the server also sets
    /// <c>episode_id</c>/<c>series_id</c> on it while the recipient can open the title.
    /// </summary>
    public static bool IsIssueNotice(AppNotification notification) => IssueText.IsNotification(notification.Type);

    /// <summary>The report an issue notice opens, or null to open the Issues list.</summary>
    public static string? IssueReportId(AppNotification notification)
        => IsIssueNotice(notification) && !string.IsNullOrWhiteSpace(notification.ReasonFlags.ReportId) ? notification.ReasonFlags.ReportId : null;

    /// <summary>The title an inbox notice opens; null for an issue notice (see <see cref="IsIssueNotice"/>) or none.</summary>
    public static NotificationDestination? Resolve(AppNotification notification)
    {
        if (IsIssueNotice(notification)) return null;
        if (!string.IsNullOrWhiteSpace(notification.EpisodeId)) return new(notification.EpisodeId, null, null);
        if (!string.IsNullOrWhiteSpace(notification.SeriesId)) return new(notification.SeriesId, null, null);
        if (notification.Type is "request.approved" or "request.declined" &&
            notification.ReasonFlags is { MediaType: "movie" or "series", TmdbId: > 0 } flags)
            return new(null, flags.MediaType, flags.TmdbId);
        return null;
    }
}
