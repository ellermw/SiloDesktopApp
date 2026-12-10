using System.Net;
using System.Text.Json;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Models.Issues;
using SiloPlayer.Core.Models.Playback;
using SiloPlayer.Core.Services;
using SiloPlayer.ViewModels;

namespace SiloPlayer.Tests;

/// <summary>"Report an issue" (WebUI components/issues/ReportProblemDialog.tsx and reportProblemVersions.ts at bc17dc056).</summary>
public sealed class ReportIssueViewModelTests
{
    private const string StatusWithOddCategories = """
        {"allowed":true,"categories":["audio","video","lighting","other","audio","subtitles"],"comments_supported":true,
         "revision":"rev-7","shared_with_tracker":true,"state":"available"}
        """;
    private const string StatusWithoutVideo = """
        {"allowed":true,"categories":["audio","other"],"shared_with_tracker":true,"state":"available"}
        """;
    private static readonly string StatusAdminsOnly = IssueFixtures.StatusAvailable.Replace("\"shared_with_tracker\":true", "\"shared_with_tracker\":false", StringComparison.Ordinal);

    private sealed record Setup(IssueHarness Harness, IssueStatusStore Status, ReportIssueViewModel Model, List<string> Ids) : IDisposable
    {
        public void Dispose() { Status.Dispose(); Harness.Dispose(); }
    }

    private static Setup Create(string kind, IReadOnlyList<FileVersion>? versions = null, string? defaultFileId = null,
        ReportIssuePlayback? playback = null, Func<HttpRequestMessage, HttpResponseMessage>? create = null, string status = IssueFixtures.StatusAvailable)
    {
        var harness = new IssueHarness();
        harness.Wire.Respond = request => request.RequestUri!.AbsolutePath == "/api/v2/issues/status"
            ? IssueWire.Json(status)
            : create?.Invoke(request) ?? IssueWire.Json(IssueFixtures.EpisodeReport, HttpStatusCode.Created);
        var store = new IssueStatusStore(harness.Api, harness.Client);
        var ids = new List<string>();
        var counter = 0;
        var subject = new IssueTarget { Kind = kind, ContentId = "c-1", Title = "Severance", SeasonNumber = kind is "season" or "episode" ? 1 : null,
            EpisodeNumber = kind == "episode" ? 3 : null, EpisodeTitle = kind == "episode" ? "In Perpetuity" : null };
        var model = new ReportIssueViewModel(harness.Api, store, kind, "c-1", subject, versions, defaultFileId, playback,
            () => { var id = $"sub-{++counter}"; ids.Add(id); return id; });
        return new(harness, store, model, ids);
    }

    private static readonly FileVersion[] TwoVersions =
        [new() { FileId = 11, EditionRaw = "Theatrical", Resolution = "1080p" }, new() { FileId = 12, EditionRaw = "Director's Cut", Resolution = "2160p", Hdr = true }];

    private static JsonElement Sent(Setup s, int index = 0) => JsonDocument.Parse(
        s.Harness.Wire.Calls.Where(call => call.Method == HttpMethod.Post).ElementAt(index).Body!).RootElement;

    [Fact]
    public async Task EachOpeningReadsTheStatusFreshAndSendStaysOffUntilItArrives()
    {
        using var s = Create("movie");
        await s.Status.GetAsync();
        Assert.Equal(ReportIssueStatusState.Loading, s.Model.StatusState);
        s.Model.Category = "video";
        Assert.False(s.Model.CanSubmit);

        await s.Model.OpenAsync();

        Assert.Equal(2, s.Harness.Wire.Calls.Count(call => call.PathAndQuery == "/api/v2/issues/status"));
        Assert.Equal(ReportIssueStatusState.Ready, s.Model.StatusState);
        Assert.True(s.Model.CanSubmit);
    }

    [Fact]
    public async Task AFailedStatusReadOffersTryAgainAndKeepsSendOff()
    {
        var fail = true;
        using var s = Create("movie");
        s.Harness.Wire.Respond = request => request.RequestUri!.AbsolutePath == "/api/v2/issues/status"
            ? fail ? IssueWire.Problem(HttpStatusCode.InternalServerError, "internal") : IssueWire.Json(IssueFixtures.StatusAvailable)
            : IssueWire.Json(IssueFixtures.EpisodeReport, HttpStatusCode.Created);
        s.Model.Category = "video";
        await s.Model.OpenAsync();
        Assert.Equal(ReportIssueStatusState.Failed, s.Model.StatusState);
        Assert.IsType<ApiException>(s.Model.StatusError);
        Assert.False(s.Model.CanSubmit);

        fail = false;
        await s.Model.OpenAsync();
        Assert.Equal(ReportIssueStatusState.Ready, s.Model.StatusState);
        Assert.Null(s.Model.StatusError);
        Assert.True(s.Model.CanSubmit);
    }

    [Fact]
    public async Task CategoriesFollowTheServerOrderOnceEachWithUnknownOnesAsOther()
    {
        using var s = Create("movie", status: StatusWithOddCategories);
        await s.Model.OpenAsync();
        Assert.Equal(["audio", "video", "other", "subtitles"], s.Model.Categories);
        Assert.Null(s.Model.Category);
    }

    [Fact]
    public async Task TheDescriptionSaysWhenTheReportGoesToTheTracker()
    {
        using var s = Create("movie", status: StatusWithOddCategories);
        Assert.Null(s.Model.DescriptionKey);
        await s.Model.OpenAsync();
        Assert.True(s.Model.SharedWithTracker == true);
        Assert.Equal("web.issues.report.descriptionTracker", s.Model.DescriptionKey);
    }

    [Theory]
    [InlineData(IssueFixtures.StatusNotAllowed, ReportIssueStatusState.Unavailable, "video")]
    [InlineData("""{"allowed":false,"categories":[],"state":"disabled"}""", ReportIssueStatusState.Unavailable, null)]
    [InlineData(IssueFixtures.StatusNotConfigured, ReportIssueStatusState.Unavailable, null)]
    [InlineData(StatusWithoutVideo, ReportIssueStatusState.Ready, null)]
    [InlineData(null, ReportIssueStatusState.Unavailable, null)]
    public async Task ADelayedStatusDisarmsADeniedOrRemovedCategory(string? answer, ReportIssueStatusState state, string? selection)
    {
        using var s = Create("movie");
        await s.Status.GetAsync();
        var model = new ReportIssueViewModel(s.Harness.Api, s.Status, "movie", "c-1", null);
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        s.Harness.Wire.RespondAsync = async request =>
        {
            await hold.Task;
            return request.Method == HttpMethod.Post ? IssueWire.Json(IssueFixtures.EpisodeReport, HttpStatusCode.Created)
                : answer == null ? new HttpResponseMessage(HttpStatusCode.NotFound) : IssueWire.Json(answer);
        };
        var opening = model.OpenAsync();
        Assert.Contains("video", model.Categories);
        model.Category = "video";
        model.Description = "A draft";
        Assert.False(model.CanSubmit);
        hold.SetResult();
        await opening;

        Assert.Equal(state, model.StatusState);
        Assert.Equal(selection, model.Category);
        Assert.Equal("A draft", model.Description);
        if (state == ReportIssueStatusState.Unavailable) Assert.NotNull(model.UnavailableKey);
        Assert.False(model.CanSubmit);
        model.Category = "video"; // Even a stale click cannot re-arm a removed selection.
        await model.SubmitAsync();
        Assert.DoesNotContain(s.Harness.Wire.Calls, call => call.Method == HttpMethod.Post);
    }

    [Fact]
    public async Task TheAudienceWaitsForThisOpeningsOwnReadAndAFailedReadTakesItAway()
    {
        // Official #5908: an earlier read's answer is not shown as who can read this report, before the read or after it failed.
        using var s = Create("movie");
        await s.Status.GetAsync();
        var reopened = new ReportIssueViewModel(s.Harness.Api, s.Status, "movie", "c-1", null);
        Assert.True(s.Status.Current?.SharedWithTracker);
        Assert.Null(reopened.DescriptionKey);
        reopened.FollowStatus();
        Assert.Null(reopened.DescriptionKey);
        s.Harness.Wire.Respond = _ => IssueWire.Problem(HttpStatusCode.InternalServerError, "internal");
        await reopened.OpenAsync();
        Assert.Equal(ReportIssueStatusState.Failed, reopened.StatusState);
        Assert.Null(reopened.DescriptionKey);
        reopened.FollowStatus();
        Assert.Null(reopened.DescriptionKey);
        Assert.False(reopened.CanSubmit);

        // Try again reads afresh, and that answer is shown.
        s.Harness.Wire.Respond = _ => IssueWire.Json(IssueFixtures.StatusAvailable);
        await reopened.OpenAsync();
        Assert.Equal(ReportIssueStatusState.Ready, reopened.StatusState);
        Assert.Equal("web.issues.report.descriptionTracker", reopened.DescriptionKey);
    }

    [Fact]
    public async Task AFailedRecheckAfterAGoodReadTakesTheAudienceAwayAndSendsNothing()
    {
        using var s = Create("movie", status: StatusAdminsOnly);
        await s.Model.OpenAsync();
        Assert.Equal("web.issues.report.description", s.Model.DescriptionKey);
        s.Model.Category = "video";
        s.Harness.Wire.Respond = request => request.Method == HttpMethod.Post
            ? IssueWire.Json(IssueFixtures.EpisodeReport, HttpStatusCode.Created) : IssueWire.Problem(HttpStatusCode.InternalServerError, "internal");

        await s.Model.SubmitAsync();
        Assert.DoesNotContain(s.Harness.Wire.Calls, call => call.Method == HttpMethod.Post);
        Assert.Equal(ReportIssueStatusState.Failed, s.Model.StatusState);
        Assert.Null(s.Model.DescriptionKey);
        Assert.False(s.Model.CanSubmit);
    }

    [Fact]
    public async Task SendRechecksTheAudienceAndRequiresAnotherClickIfItChanged()
    {
        using var s = Create("movie", status: StatusAdminsOnly);
        await s.Model.OpenAsync();
        Assert.Equal("web.issues.report.description", s.Model.DescriptionKey);
        s.Model.Category = "video";
        s.Model.Description = "An unsent draft";
        s.Harness.Wire.Respond = request => request.Method == HttpMethod.Post
            ? IssueWire.Json(IssueFixtures.EpisodeReport, HttpStatusCode.Created) : IssueWire.Json(IssueFixtures.StatusAvailable);

        await s.Model.SubmitAsync();
        Assert.DoesNotContain(s.Harness.Wire.Calls, call => call.Method == HttpMethod.Post);
        Assert.Equal("web.issues.report.descriptionTracker", s.Model.DescriptionKey);
        Assert.Equal("An unsent draft", s.Model.Description);
        Assert.True(s.Model.CanSubmit);

        await s.Model.SubmitAsync();
        Assert.Equal("An unsent draft", Sent(s).GetProperty("description").GetString());
    }

    [Fact]
    public async Task AVisitCancelledWhileConfirmingStatusNeverStartsThePost()
    {
        using var s = Create("movie");
        using var visit = new CancellationTokenSource();
        await s.Model.OpenAsync();
        s.Model.Category = "video";
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        s.Harness.Wire.RespondAsync = async request =>
        {
            if (request.Method == HttpMethod.Get) await hold.Task;
            return IssueWire.Json(IssueFixtures.StatusAvailable);
        };
        var sending = s.Model.SubmitAsync(visit.Token);
        visit.Cancel();
        hold.SetResult();
        await sending;
        Assert.DoesNotContain(s.Harness.Wire.Calls, call => call.Method == HttpMethod.Post);
        Assert.Null(s.Model.Created);
    }

    [Theory]
    [InlineData("movie", 2, true)]
    [InlineData("episode", 2, true)]
    [InlineData("movie", 1, false)]
    [InlineData("episode", 0, false)]
    [InlineData("series", 2, false)]
    [InlineData("season", 2, false)]
    public void TheVersionPickerIsForAMovieOrEpisodeWithTwoOrMoreVersions(string kind, int count, bool shown)
    {
        using var s = Create(kind, TwoVersions.Take(count).ToArray());
        Assert.Equal(shown, s.Model.ShowVersionPicker);
    }

    [Fact]
    public void ThePlayersReportNeverShowsThePicker()
    {
        using var s = Create("episode", TwoVersions, playback: new("sess-1", 754000, "12", null));
        Assert.False(s.Model.ShowVersionPicker);
    }

    [Theory]
    [InlineData("12", "12")]
    [InlineData("99", "all")]
    [InlineData(null, "all")]
    public void ThePickerStartsOnTheExplicitlyPickedVersionElseAllVersions(string? picked, string start)
    {
        using var s = Create("movie", TwoVersions, picked);
        Assert.Equal(start, s.Model.FileId);
    }

    [Fact]
    public async Task OtherNeedsDetailsAndTheLabelSaysSo()
    {
        using var s = Create("movie");
        await s.Model.OpenAsync();
        Assert.Equal("web.issues.report.noteLabel", s.Model.NoteLabelKey);
        s.Model.Category = "other";
        Assert.Equal("web.issues.report.noteLabelRequired", s.Model.NoteLabelKey);
        Assert.True(s.Model.NeedsDescription);
        Assert.False(s.Model.CanSubmit);
        s.Model.Description = "   ";
        Assert.True(s.Model.NeedsDescription);
        s.Model.Description = "The poster is from another film.";
        Assert.False(s.Model.NeedsDescription);
        Assert.True(s.Model.CanSubmit);
    }

    [Fact]
    public async Task OverTwoThousandCharactersCannotBeSent()
    {
        using var s = Create("movie");
        await s.Model.OpenAsync();
        s.Model.Category = "audio";
        s.Model.Description = new string('a', 2000);
        Assert.False(s.Model.TooLong);
        Assert.True(s.Model.CanSubmit);
        s.Model.Description = new string('a', 2001);
        Assert.True(s.Model.TooLong);
        Assert.False(s.Model.CanSubmit);
    }

    [Fact]
    public async Task ABareReportSendsTheTargetAndCategoryOnly()
    {
        using var s = Create("series");
        await s.Model.OpenAsync();
        s.Model.Category = "metadata";
        await s.Model.SubmitAsync();
        Assert.Equal("""{"submission_id":"sub-1","target":{"kind":"series","content_id":"c-1"},"category":"metadata"}""",
            s.Harness.Wire.Calls.Single(call => call.Method == HttpMethod.Post).Body);
    }

    [Fact]
    public async Task TheDetailsAreTrimmedAndAChosenVersionIsSent()
    {
        using var s = Create("movie", TwoVersions);
        await s.Model.OpenAsync();
        s.Model.Category = "video";
        s.Model.Description = "  Green blocks after 20 minutes.  \n";
        s.Model.FileId = "12";
        await s.Model.SubmitAsync();
        var body = Sent(s);
        Assert.Equal("Green blocks after 20 minutes.", body.GetProperty("description").GetString());
        Assert.Equal("12", body.GetProperty("media_file_id").GetString());
        Assert.False(body.TryGetProperty("position_ms", out _));
    }

    [Fact]
    public async Task AllVersionsSendsNoVersionAndNeitherDoesASingleVersion()
    {
        using var s = Create("movie", TwoVersions);
        await s.Model.OpenAsync();
        s.Model.Category = "video";
        await s.Model.SubmitAsync();
        Assert.False(Sent(s).TryGetProperty("media_file_id", out _));

        using var single = Create("movie", TwoVersions.Take(1).ToArray(), "11");
        await single.Model.OpenAsync();
        single.Model.Category = "video";
        await single.Model.SubmitAsync();
        Assert.False(Sent(single).TryGetProperty("media_file_id", out _));
    }

    [Fact]
    public async Task ThePlayersReportCarriesThePlaybackAndLeavesOutEmptyObservations()
    {
        using var s = Create("episode", TwoVersions, playback: new("sess-1", 754321.6, "12", new() { SubtitleDelayMs = -250, DroppedFrames = null, DecodeEngine = "" }));
        await s.Model.OpenAsync();
        s.Model.Category = "subtitles";
        await s.Model.SubmitAsync();
        var body = Sent(s);
        Assert.Equal("sess-1", body.GetProperty("playback_session_id").GetString());
        Assert.Equal(754322, body.GetProperty("position_ms").GetInt64());
        Assert.Equal("12", body.GetProperty("media_file_id").GetString());
        var observations = body.GetProperty("client_observations");
        Assert.Equal(-250, observations.GetProperty("subtitle_delay_ms").GetInt64());
        Assert.False(observations.TryGetProperty("dropped_frames", out _));
        Assert.False(observations.TryGetProperty("decode_engine", out _));

        using var bare = Create("movie", playback: new("sess-2", -5, null, new()));
        await bare.Model.OpenAsync();
        bare.Model.Category = "audio";
        await bare.Model.SubmitAsync();
        var plain = Sent(bare);
        Assert.Equal(0, plain.GetProperty("position_ms").GetInt64());
        Assert.False(plain.TryGetProperty("media_file_id", out _));
        Assert.False(plain.TryGetProperty("client_observations", out _));
    }

    [Fact]
    public async Task ARetryOfTheSameReportKeepsItsSubmissionIdAndAChangeStartsANewOne()
    {
        var answers = new Queue<HttpResponseMessage>([
            IssueWire.Problem(HttpStatusCode.BadGateway, "bad_gateway"),
            IssueWire.Problem(HttpStatusCode.BadGateway, "bad_gateway"),
            IssueWire.Problem(HttpStatusCode.BadGateway, "bad_gateway"),
            IssueWire.Json(IssueFixtures.EpisodeReport, HttpStatusCode.Created)]);
        using var s = Create("movie", create: _ => answers.Dequeue());
        await s.Model.OpenAsync();
        s.Model.Category = "video";

        await s.Model.SubmitAsync();
        await s.Model.SubmitAsync();
        s.Model.Description = "Now with details";
        await s.Model.SubmitAsync();
        await s.Model.SubmitAsync();

        var ids = Enumerable.Range(0, 4).Select(index => Sent(s, index).GetProperty("submission_id").GetString()).ToArray();
        Assert.Equal(["sub-1", "sub-1", "sub-2", "sub-2"], ids);
        Assert.NotNull(s.Model.Created);
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound, "not_found", null, "This title isn't available to you anymore.")]
    [InlineData(HttpStatusCode.Conflict, "capability_disabled", null, "Issues are turned off on this server.")]
    [InlineData(HttpStatusCode.TooManyRequests, "rate_limited", 3600, "You can't report more issues right now. Try again later.")]
    [InlineData(HttpStatusCode.TooManyRequests, "rate_limited", null, "You have too many open issues. You can report more once some are resolved.")]
    [InlineData(HttpStatusCode.Conflict, "conflict", null, "server words")]
    [InlineData(HttpStatusCode.UnprocessableEntity, "validation_failed", null, "server words")]
    public async Task EveryRefusalReadsAsTheDialogExplainsIt(HttpStatusCode code, string type, int? retryAfter, string text)
    {
        using var _ = AppStrings.UseForCurrentFlow(IssueLocales.English);
        using var s = Create("movie", create: _ => IssueWire.Problem(code, type, "server words", retryAfter is { } seconds ? TimeSpan.FromSeconds(seconds) : null));
        await s.Model.OpenAsync();
        s.Model.Category = "video";
        await s.Model.SubmitAsync();
        Assert.Equal(text, s.Model.Error);
        Assert.Null(s.Model.Created);
        Assert.False(s.Model.IsSending);
        Assert.True(s.Model.CanSubmit);
    }

    [Fact]
    public async Task AFailureWithoutServerWordsReadsTheGenericLine()
    {
        using var _ = AppStrings.UseForCurrentFlow(IssueLocales.English);
        using var s = Create("movie", create: _ => new HttpResponseMessage(HttpStatusCode.BadGateway) { Content = new StringContent("upstream") });
        await s.Model.OpenAsync();
        s.Model.Category = "video";
        await s.Model.SubmitAsync();
        Assert.Equal("Couldn't report this issue. Try again.", s.Model.Error);
    }

    [Fact]
    public async Task ASentReportThanksTheViewerAndClearsTheError()
    {
        var first = true;
        using var s = Create("movie", create: _ =>
        {
            if (!first) return IssueWire.Json(IssueFixtures.EpisodeReport, HttpStatusCode.Created);
            first = false;
            return IssueWire.Problem(HttpStatusCode.BadGateway, "bad_gateway", "Try later");
        });
        await s.Model.OpenAsync();
        s.Model.Category = "video";
        await s.Model.SubmitAsync();
        Assert.NotNull(s.Model.Error);
        await s.Model.SubmitAsync();
        Assert.Null(s.Model.Error);
        Assert.Equal("rep-1", s.Model.Created!.Id);
    }

    [Fact]
    public async Task NothingIsSentWhileSendingOrWithoutACategory()
    {
        var hold = new TaskCompletionSource();
        using var s = Create("movie");
        await s.Model.OpenAsync();
        await s.Model.SubmitAsync();
        Assert.DoesNotContain(s.Harness.Wire.Calls, call => call.Method == HttpMethod.Post);

        s.Harness.Wire.RespondAsync = async request =>
        {
            if (request.Method == HttpMethod.Post) await hold.Task;
            return request.Method == HttpMethod.Post ? IssueWire.Json(IssueFixtures.EpisodeReport, HttpStatusCode.Created) : IssueWire.Json(IssueFixtures.StatusAvailable);
        };
        s.Model.Category = "video";
        var sending = s.Model.SubmitAsync();
        Assert.True(s.Model.IsSending);
        Assert.False(s.Model.CanSubmit);
        await s.Model.SubmitAsync();
        hold.SetResult();
        await sending;
        Assert.Single(s.Harness.Wire.Calls.Where(call => call.Method == HttpMethod.Post));
    }

    [Fact]
    public void TheSubjectNamesTheTitleAndFromThePlayerThePosition()
    {
        using var _ = AppStrings.UseForCurrentFlow(IssueLocales.English);
        using var episode = Create("episode");
        Assert.Equal("Severance · S01E03 · In Perpetuity", episode.Model.SubjectText);
        using var season = Create("season");
        Assert.Equal("Severance · Season 1", season.Model.SubjectText);
        using var movie = Create("movie");
        Assert.Equal("Severance", movie.Model.SubjectText);
        using var playing = Create("episode", playback: new("sess-1", 754000, "12", null));
        Assert.Equal("Severance · S01E03 · In Perpetuity · at 12:34", playing.Model.SubjectText);
    }

    [Fact]
    public void VersionChoicesReadEditionAndQualityThenFallBack()
    {
        using var _ = AppStrings.UseForCurrentFlow(IssueLocales.English);
        Assert.Equal("Director's Cut · 2160p HDR", IssueText.VersionChoiceLabel(" Director's Cut ", "2160p HDR", 12, null, null));
        Assert.Equal("Director's Cut", IssueText.VersionChoiceLabel("Director's Cut", "", 12, null, null));
        Assert.Equal("1080p", IssueText.VersionChoiceLabel(null, "1080p", 12, null, null));
        Assert.Equal("Version 12", IssueText.VersionChoiceLabel("  ", null, 12, null, null));
        Assert.Equal("1080p · Part 2", IssueText.VersionChoiceLabel(null, "1080p", 12, 2, 3));
        Assert.Equal("1080p", IssueText.VersionChoiceLabel(null, "1080p", 12, 1, 1));
    }
}
