using System.Net;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Models.Catalog;
using SiloPlayer.Core.Models.Issues;
using SiloPlayer.Core.Services;

namespace SiloPlayer.Tests;

/// <summary>Issue labels and error texts (WebUI <c>web/src/lib/issueText.ts</c> and the report dialog at bc17dc056), in English.</summary>
public sealed class IssueTextTests
{
    private static IDisposable English() => AppStrings.UseForCurrentFlow(IssueLocales.English);

    [Theory]
    [InlineData("video", "Video")]
    [InlineData("audio", "Audio")]
    [InlineData("subtitles", "Subtitles")]
    [InlineData("metadata", "Details or artwork")]
    [InlineData("version", "Wrong version or edition")]
    [InlineData("other", "Other")]
    [InlineData("lighting", "Other")]
    [InlineData("", "Other")]
    [InlineData(null, "Other")]
    public void CategoriesReadAsTheWebUiAndAnUnknownOneReadsAsOther(string? category, string label)
    {
        using var _ = English();
        Assert.Equal(label, IssueText.CategoryLabel(category));
    }

    [Fact]
    public void CategoriesKeepTheServersDisplayOrder()
    {
        Assert.Equal(["video", "audio", "subtitles", "metadata", "version", "other"], IssuesApi.Categories);
        Assert.Equal("other", IssuesApi.KnownCategory("lighting"));
        Assert.Equal("audio", IssuesApi.KnownCategory("audio"));
        Assert.Equal(2000, IssuesApi.DescriptionMax);
        Assert.Equal(25, IssuesApi.PageSize);
    }

    [Theory]
    [InlineData("open", "Open")]
    [InlineData("resolved", "Resolved")]
    [InlineData("dismissed", "Dismissed")]
    [InlineData("archived", "archived")]
    public void StatusLabels(string status, string label)
    {
        using var _ = English();
        Assert.Equal(label, IssueText.StatusLabel(status));
    }

    [Theory]
    [InlineData("resolved", "Resolved")]
    [InlineData("dismissed", "Dismissed")]
    [InlineData("open", "Reopened")]
    [InlineData("triaged", "Status changed to triaged")]
    [InlineData("", "Updated")]
    [InlineData(null, "Updated")]
    public void TimelineStatusChanges(string? statusTo, string text)
    {
        using var _ = English();
        Assert.Equal(text, IssueText.StatusChangeText(statusTo));
    }

    [Theory]
    [InlineData("you", null, "You")]
    [InlineData("admin", "Mark", "Mark")]
    [InlineData("admin", null, "Admin")]
    [InlineData("admin", "", "Admin")]
    [InlineData("system", null, "Server")]
    [InlineData("tracker", "Linear", "Server")]
    public void TimelineAuthors(string author, string? name, string label)
    {
        using var _ = English();
        Assert.Equal(label, IssueText.AuthorLabel(new IssueActivityEntry { Author = author, AuthorName = name }));
    }

    [Fact]
    public void EpisodeCodesArePaddedLikeTheEpisodeCards()
    {
        using var _ = English();
        Assert.Equal("S01E03", IssueText.EpisodeCode(1, 3));
        Assert.Equal("S12E104", IssueText.EpisodeCode(12, 104));
        Assert.Null(IssueText.EpisodeCode(1, null));
        Assert.Null(IssueText.EpisodeCode(null, 3));
    }

    [Fact]
    public void VersionLabelsFallBackFromLabelToResolutionToSpecificVersion()
    {
        using var _ = English();
        Assert.Equal("All versions", IssueText.VersionLabel(null));
        Assert.Equal("Director's Cut · 2160p HDR · HEVC", IssueText.VersionLabel(new IssueVersion { Label = "Director's Cut · 2160p HDR · HEVC", Resolution = "2160p" }));
        Assert.Equal("1080p", IssueText.VersionLabel(new IssueVersion { Label = "", Resolution = "1080p" }));
        Assert.Equal("Specific version", IssueText.VersionLabel(new IssueVersion { Label = "" }));
    }

    [Fact]
    public void TargetNamesForMovieSeriesSeasonEpisodeAndReceipt()
    {
        using var _ = English();
        Assert.Equal("1917", IssueText.TargetName(new IssueTarget { Kind = "movie", ContentId = "m", Title = "1917" }));
        Assert.Equal("Severance", IssueText.TargetName(new IssueTarget { Kind = "series", ContentId = "s", Title = "Severance", SeasonNumber = 2 }));
        Assert.Equal("Severance · Season 2", IssueText.TargetName(new IssueTarget { Kind = "season", ContentId = "s2", Title = "Severance", SeasonNumber = 2 }));
        Assert.Equal("1883 · S01E02 · Behind Us, a Cliff", IssueText.TargetName(new IssueTarget
            { Kind = "episode", ContentId = "e", Title = "1883", SeasonNumber = 1, EpisodeNumber = 2, EpisodeTitle = "Behind Us, a Cliff" }));
        Assert.Equal("1883 · S01E02", IssueText.TargetName(new IssueTarget { Kind = "episode", ContentId = "e", Title = "1883", SeasonNumber = 1, EpisodeNumber = 2 }));
        Assert.Equal("1883 · Behind Us, a Cliff", IssueText.TargetName(new IssueTarget { Kind = "episode", ContentId = "e", Title = "1883", EpisodeTitle = "Behind Us, a Cliff" }));
        // A receipt keeps no title.
        Assert.Equal("Untitled", IssueText.TargetName(new IssueTarget { Kind = "movie", ContentId = "" }));
        Assert.Equal("Untitled", IssueText.TargetName(null));
        Assert.Equal("Untitled", IssueText.TargetTitle(null));
        Assert.Null(IssueText.TargetDetail(new IssueTarget { Kind = "season", Title = "Severance" }));
    }

    [Theory]
    [InlineData(0, "0:00")]
    [InlineData(-5000, "0:00")]
    [InlineData(59_999, "0:59")]
    [InlineData(754_000, "12:34")]
    [InlineData(3_723_000, "1:02:03")]
    public void PositionsReadLikeThePlayerClock(long positionMs, string text)
        => Assert.Equal(text, IssueText.Position(positionMs));

    [Fact]
    public void NoticeSubjects()
    {
        using var _ = English();
        Assert.Equal("Severance · S01E03", IssueText.NoticeSubject("Severance", 1, 3));
        Assert.Equal("Severance · Season 2", IssueText.NoticeSubject("Severance", 2, null));
        Assert.Equal("1917", IssueText.NoticeSubject("1917", null, null));
        Assert.Null(IssueText.NoticeSubject(null, 1, 3));
        Assert.Null(IssueText.NoticeSubject("", null, null));
    }

    [Theory]
    [InlineData("issue.resolved", null, "Your issue was resolved")]
    [InlineData("issue.resolved", "Replaced the file.", "Resolved: Replaced the file.")]
    [InlineData("issue.dismissed", "", "Your issue was dismissed")]
    [InlineData("issue.dismissed", "Works here.", "Dismissed: Works here.")]
    [InlineData("issue.reply", null, "An admin replied to your issue")]
    [InlineData("issue.reply", "Which device?", "Admin replied: Which device?")]
    public void NoticeBodiesWithAndWithoutANote(string type, string? note, string text)
    {
        using var _ = English();
        Assert.Equal(text, IssueText.NoticeBody(type, note));
    }

    [Fact]
    public void IssueNotificationTypes()
    {
        Assert.True(IssueText.IsNotification("issue.resolved"));
        Assert.True(IssueText.IsNotification("issue.dismissed"));
        Assert.True(IssueText.IsNotification("issue.reply"));
        Assert.False(IssueText.IsNotification("episode.new"));
        Assert.False(IssueText.IsNotification(null));
    }

    [Theory]
    [InlineData(3, null, "Season 3")]
    [InlineData(0, null, "Specials")]
    [InlineData(1, true, "Specials")]
    public void ASeasonWithoutASeriesTitleIsNamedByItsNumber(int number, bool? specials, string expected)
    {
        using var english = English();
        var target = IssueText.TargetOfItem(new MediaItemDetail { ContentId = "s", Title = "The Final Act", SeasonNumber = number, IsSpecials = specials }, "season");
        Assert.Equal(expected, target.Title);
        Assert.Equal(expected, IssueText.TargetName(target));

        using var japanese = AppStrings.UseForCurrentFlow(LocaleService.Shared.Create(AppLocaleResolution.Resolve("ja", ["en-US"], "en-US")));
        var translated = SeasonLabels.DisplayName(specials == true ? 0 : number);
        Assert.NotEqual(expected, translated);
        Assert.Equal(translated, target.Title);
        Assert.Equal(translated, IssueText.TargetName(target));
    }

    [Fact]
    public void TheTargetOfACatalogItemNamesTheSeriesForASeasonOrEpisode()
    {
        var episode = new MediaItemDetail { ContentId = "ep-3", Title = "In Perpetuity", SeriesTitle = "Severance", SeasonNumber = 1, EpisodeNumber = 3 };
        var target = IssueText.TargetOfItem(episode, "episode");
        Assert.Equal(("episode", "ep-3", "Severance", "In Perpetuity"), (target.Kind, target.ContentId, target.Title, target.EpisodeTitle));
        Assert.Equal(1L, target.SeasonNumber);
        Assert.Equal(3L, target.EpisodeNumber);

        var season = IssueText.TargetOfItem(new MediaItemDetail { ContentId = "s1", Title = "Season 1", SeriesTitle = "Severance", SeasonNumber = 1 }, "season");
        Assert.Equal(("season", "Severance"), (season.Kind, season.Title));
        Assert.Null(season.EpisodeTitle);
        Assert.Equal(1L, season.SeasonNumber);

        var movie = IssueText.TargetOfItem(new MediaItemDetail { ContentId = "m", Title = "1917", SeriesTitle = "ignored", SeasonNumber = 9 }, "movie");
        Assert.Equal(("movie", "1917"), (movie.Kind, movie.Title));
        Assert.Null(movie.SeasonNumber);
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound, "not_found", null, "This title isn't available to you anymore.")]
    [InlineData(HttpStatusCode.Conflict, "capability_disabled", null, "Issues are turned off on this server.")]
    [InlineData(HttpStatusCode.TooManyRequests, "rate_limited", 60, "You can't report more issues right now. Try again later.")]
    [InlineData(HttpStatusCode.TooManyRequests, "rate_limited", null, "You have too many open issues. You can report more once some are resolved.")]
    [InlineData(HttpStatusCode.Conflict, "conflict", null, "server words")]
    [InlineData(HttpStatusCode.UnprocessableEntity, "validation_failed", null, "server words")]
    public void CreateErrorTexts(HttpStatusCode code, string type, int? retryAfter, string text)
    {
        using var _ = English();
        Assert.Equal(text, IssueText.CreateErrorText(Problem(code, type, "server words", retryAfter)));
    }

    [Fact]
    public void ACreateFailureWithoutServerWordsReadsAsTheGenericLine()
    {
        using var _ = English();
        Assert.Equal("Couldn't report this issue. Try again.", IssueText.CreateErrorText(Problem(HttpStatusCode.InternalServerError, "internal", null)));
        Assert.Equal("Couldn't report this issue. Try again.", IssueText.CreateErrorText(new HttpRequestException("offline")));
        Assert.Equal("Title only", IssueText.CreateErrorText(new ApiException("x", "HTTP 500", 500) { ProblemTitle = "Title only" }));
    }

    [Fact]
    public void ActionAndDetailErrorTexts()
    {
        using var _ = English();
        Assert.Equal("Daily limit reached.", IssueText.ActionErrorText(Problem(HttpStatusCode.TooManyRequests, "rate_limited", "Daily limit reached.", 60)));
        Assert.Equal("Something went wrong. Try again.", IssueText.ActionErrorText(Problem(HttpStatusCode.InternalServerError, "internal", null)));
        Assert.Equal("Something went wrong. Try again.", IssueText.ReopenErrorText(Problem(HttpStatusCode.InternalServerError, "internal", null)));
        Assert.Equal("Another open issue already covers this.", IssueText.ReopenErrorText(Problem(HttpStatusCode.Conflict, "conflict", "x")));
        Assert.Equal("This issue doesn't exist or was withdrawn.", IssueText.DetailLoadErrorText(Problem(HttpStatusCode.NotFound, "not_found", "x")));
        Assert.Equal("Couldn't load this issue.", IssueText.DetailLoadErrorText(Problem(HttpStatusCode.InternalServerError, "internal", "x")));
        Assert.Equal("Couldn't load this issue.", IssueText.DetailLoadErrorText(new HttpRequestException("offline")));
    }

    private static ApiException Problem(HttpStatusCode code, string type, string? detail, int? retryAfter = null)
        => new(type, detail ?? $"HTTP {(int)code}", (int)code, retryAfterSeconds: retryAfter)
        {
            ProblemType = type,
            ProblemDetail = detail,
        };
}
