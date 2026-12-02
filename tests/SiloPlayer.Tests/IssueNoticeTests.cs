using System.Text.Json;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Models.Notifications;
using SiloPlayer.Core.Services;

namespace SiloPlayer.Tests;

/// <summary>
/// Issue notices (issue.resolved, issue.dismissed, issue.reply; official #5579): their reason flags, inbox text, toast and
/// link (NotificationInbox.tsx, notifications.ts and api/v2/notifications.ts at bc17dc056).
/// </summary>
public sealed class IssueNoticeTests
{
    private static string Notice(string id, string type, string? title, int? season, int? episode, string? reportId, string? note, bool namesEpisode = true)
    {
        var flags = new Dictionary<string, object?>
        {
            ["activity_id"] = "act-" + id, ["issue_id"] = "iss-" + id, ["category"] = "subtitles",
            ["target_kind"] = episode != null ? "episode" : season != null ? "season" : "movie", ["episode_title"] = episode != null ? "In Perpetuity" : null,
        };
        if (reportId != null) flags["report_id"] = reportId;
        if (title != null) flags["title"] = title;
        if (season != null) flags["season_number"] = season;
        if (episode != null) flags["episode_number"] = episode;
        if (note != null) flags["note"] = note;
        return JsonSerializer.Serialize(new
        {
            id, type, profile_id = "viewer", series_id = namesEpisode ? "s-1" : null, episode_id = namesEpisode && episode != null ? "e-3" : null,
            reason_flags = flags, created_at = "2026-11-30T10:00:00Z",
        });
    }

    private static AppNotification Parse(string json) => JsonSerializer.Deserialize<AppNotification>(json,
        new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower })!;

    [Fact]
    public async Task TheInboxReadsAnIssueNoticesReasonFlags()
    {
        using var h = new IssueHarness();
        h.Wire.Respond = _ => IssueWire.Json("{\"items\":[" + Notice("n1", "issue.reply", "Severance", 1, 3, "rep-1", "Which player?") + "],\"page\":{\"has_more\":false}}");
        var list = await new NotificationsApi(h.Client).GetNotificationsAsync();
        var flags = Assert.Single(list.Notifications).ReasonFlags;
        Assert.Equal(("act-n1", "iss-n1", "rep-1", "subtitles", "episode"), (flags.ActivityId, flags.IssueId, flags.ReportId, flags.Category, flags.TargetKind));
        Assert.Equal(("Severance", "In Perpetuity", "Which player?"), (flags.Title, flags.EpisodeTitle, flags.Note));
        Assert.Equal(1, flags.SeasonNumber);
        Assert.Equal(3, flags.EpisodeNumber);
    }

    [Theory]
    [InlineData("issue.reply", "Severance", 1, 3, "Which player?", "Severance · S01E03", "Admin replied: Which player?")]
    [InlineData("issue.reply", "Severance", 1, 3, null, "Severance · S01E03", "An admin replied to your issue")]
    [InlineData("issue.resolved", "1917", null, null, null, "1917", "Your issue was resolved")]
    [InlineData("issue.resolved", "1917", null, null, "Replaced the file.", "1917", "Resolved: Replaced the file.")]
    [InlineData("issue.dismissed", "The Bear", 2, null, "Works here.", "The Bear · Season 2", "Dismissed: Works here.")]
    [InlineData("issue.dismissed", "The Bear", 2, null, null, "The Bear · Season 2", "Your issue was dismissed")]
    [InlineData("issue.resolved", null, 1, 3, null, "An issue you reported", "Your issue was resolved")]
    public void InboxTitleAndLine(string type, string? title, int? season, int? episode, string? note, string expectedTitle, string expectedLine)
    {
        using var _ = AppStrings.UseForCurrentFlow(IssueLocales.English);
        var notification = Parse(Notice("n", type, title, season, episode, "rep", note));
        Assert.Equal(expectedTitle, IssueText.NoticeTitle(notification));
        Assert.Equal(expectedTitle, notification.DisplayTitle);
        Assert.Equal(expectedLine, notification.Subtitle);
    }

    [Fact]
    public void AnIssueNoticeOpensItsIssueBeforeTheEpisodeOrSeriesItNames()
    {
        var reply = Parse(Notice("n", "issue.reply", "Severance", 1, 3, "rep-1", null));
        Assert.Equal("e-3", reply.EpisodeId);
        Assert.True(NotificationNavigation.IsIssueNotice(reply));
        Assert.Equal("rep-1", NotificationNavigation.IssueReportId(reply));
        Assert.Null(NotificationNavigation.Resolve(reply));

        var noReport = Parse(Notice("n", "issue.resolved", null, null, null, null, null));
        Assert.True(NotificationNavigation.IsIssueNotice(noReport));
        Assert.Null(NotificationNavigation.IssueReportId(noReport));

        var episode = Parse(Notice("n", "episode.available", "Severance", 1, 3, null, null));
        Assert.False(NotificationNavigation.IsIssueNotice(episode));
        Assert.Null(NotificationNavigation.IssueReportId(episode));
        Assert.Equal("e-3", NotificationNavigation.Resolve(episode)!.ContentId);
    }

    [Fact]
    public void IssueNoticesAreNeverGrouped()
    {
        var notices = new[]
        {
            Parse(Notice("a", "issue.reply", "Severance", 1, 3, "rep-1", null)),
            Parse(Notice("b", "issue.resolved", "Severance", 1, 3, "rep-1", null)),
        };
        var entries = NotificationInboxGroups.Group(notices, DateTimeOffset.Parse("2026-11-30T12:00:00Z"), TimeZoneInfo.Utc).SelectMany(section => section.Entries).ToArray();
        Assert.Equal(2, entries.Length);
        Assert.All(entries, entry => Assert.Single(entry.Notifications));
    }

    [Theory]
    [InlineData("issue.reply", "Severance", 1, 3, "Which player?", "Severance · S01E03\nAdmin replied: Which player?")]
    [InlineData("issue.resolved", "1917", null, null, null, "1917\nYour issue was resolved")]
    [InlineData("issue.dismissed", "The Bear", 2, null, "Works here.", "The Bear · Season 2\nDismissed: Works here.")]
    [InlineData("issue.dismissed", null, null, null, null, "An issue you reported\nYour issue was dismissed")]
    public void TheToastReadsTheSubjectAndWhatHappened(string type, string? title, int? season, int? episode, string? note, string text)
    {
        using var _ = AppStrings.UseForCurrentFlow(IssueLocales.English);
        using var payload = JsonDocument.Parse(Notice("n", type, title, season, episode, "rep", note));
        var toast = NotificationToastRules.For(payload.RootElement);
        Assert.NotNull(toast);
        Assert.Equal(text, toast!.Render(part => part.Key == null ? part.Text : AppStrings.Get(part.Key, part.Arguments, part.Text)));
    }

    [Theory]
    [InlineData("1e30", "3", "Severance")]
    [InlineData("1.5", "3", "Severance")]
    [InlineData("1", "1e30", "Severance · Season 1")]
    [InlineData("1", "1.5", "Severance · Season 1")]
    public void TheToastTreatsInvalidSeasonAndEpisodeNumbersAsMissing(string season, string episode, string expectedTitle)
    {
        using var _ = AppStrings.UseForCurrentFlow(IssueLocales.English);
        using var payload = JsonDocument.Parse($$"""
            {
                "type": "issue.reply",
                "reason_flags": { "title": "Severance", "season_number": {{season}}, "episode_number": {{episode}} }
            }
            """);
        Assert.Equal(expectedTitle, NotificationToastRules.For(payload.RootElement)?.Title.Text);
    }
}
