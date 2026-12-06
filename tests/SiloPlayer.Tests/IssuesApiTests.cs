using System.Net;
using System.Text.Json;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Models.Issues;
using SiloPlayer.Core.Services;

namespace SiloPlayer.Tests;

/// <summary>
/// The viewer issues API (official #5579, WebUI <c>web/src/api/v2/issues.ts</c> at bc17dc056): every request
/// shape, every answer shape and every refusal the WebUI handles, against hand-written fixtures.
/// </summary>
public sealed class IssuesApiTests
{
    [Fact]
    public async Task StatusIsAProfileScopedReadThatCarriesItsValidator()
    {
        using var h = new IssueHarness();
        h.Wire.Respond = _ => IssueWire.Json(IssueFixtures.StatusAvailable, etag: "\"st-1\"");

        var read = await h.Api.GetStatusAsync(h.Api.CaptureContext());

        var call = Assert.Single(h.Wire.Calls);
        Assert.Equal(HttpMethod.Get, call.Method);
        Assert.Equal("/api/v2/issues/status", call.PathAndQuery);
        Assert.Equal("profile-a", call.ProfileId);
        Assert.Null(call.IfNoneMatch);
        Assert.False(read.NotModified);
        Assert.Equal("\"st-1\"", read.ETag);
        var status = read.Value!;
        Assert.Equal(IssuesApi.Categories, status.Categories);
        Assert.True(status.Allowed);
        Assert.True(status.CommentsSupported);
        Assert.True(status.SharedWithTracker);
        Assert.Equal("rev-1", status.Revision);
        Assert.Equal("available", status.State);
        Assert.True(status.CanReport);
    }

    [Fact]
    public async Task TheTrackerCommentRelayMembersOfTheStatusAreReadAndAbsentOnOlderServers()
    {
        using var h = new IssueHarness();
        h.Wire.Respond = _ => IssueWire.Json(IssueFixtures.StatusSharedComments);
        var shared = (await h.Api.GetStatusAsync(h.Api.CaptureContext())).Value!;
        Assert.True(shared.CommentsSharedWithTracker);
        Assert.Equal(["video", "audio"], shared.TrackerCategories);
        Assert.False(shared.SameAs(new IssueFeatureStatus { Allowed = true, CommentsSupported = true, SharedWithTracker = true, State = "available", Revision = "rev-3", Categories = [.. shared.Categories] }));

        h.Wire.Respond = _ => IssueWire.Json(IssueFixtures.StatusAvailable);
        var older = (await h.Api.GetStatusAsync(h.Api.CaptureContext())).Value!;
        Assert.False(older.CommentsSharedWithTracker);
        Assert.Empty(older.TrackerCategories);
    }

    [Theory]
    [InlineData("available", true, true)]
    [InlineData("available", false, false)]
    [InlineData("disabled", true, false)]
    [InlineData("not_configured", true, false)]
    [InlineData("unsupported", true, false)]
    [InlineData("", true, false)]
    public void ReportingIsOnOnlyWhenAvailableAndAllowed(string state, bool allowed, bool canReport)
        => Assert.Equal(canReport, new IssueFeatureStatus { State = state, Allowed = allowed }.CanReport);

    [Theory]
    [InlineData(IssueFixtures.StatusNotAllowed, "available")]
    [InlineData(IssueFixtures.StatusNotConfigured, "not_configured")]
    public async Task AServerThatDoesNotLetThisViewerReportSaysSo(string json, string state)
    {
        using var h = new IssueHarness();
        h.Wire.Respond = _ => IssueWire.Json(json);
        var status = (await h.Api.GetStatusAsync(h.Api.CaptureContext())).Value!;
        Assert.Equal(state, status.State);
        Assert.False(status.CanReport);
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.MethodNotAllowed)]
    [InlineData(HttpStatusCode.NotImplemented)]
    public async Task AnOlderServerWithoutTheIssuesApiMeansReportingOffNotAnError(HttpStatusCode code)
    {
        using var h = new IssueHarness();
        h.Wire.Respond = _ => IssueWire.Problem(code, "not_found", "no route");
        var read = await h.Api.GetStatusAsync(h.Api.CaptureContext());
        Assert.False(read.NotModified);
        Assert.Equal(IssueFeatureStatus.Unsupported, read.Value!.State);
        Assert.False(read.Value.CanReport);
        Assert.Empty(read.Value.Categories);
    }

    [Fact]
    public async Task AnOlderServerAnsweringAPlainNotFoundIsAlsoReportingOff()
    {
        using var h = new IssueHarness();
        h.Wire.Respond = _ => new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("404 page not found") };
        Assert.False((await h.Api.GetStatusAsync(h.Api.CaptureContext())).Value!.CanReport);
    }

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    public async Task OtherStatusFailuresAreErrorsForTheCallerToShow(HttpStatusCode code)
    {
        using var h = new IssueHarness();
        h.Wire.Respond = _ => IssueWire.Problem(code, "internal", "boom");
        var error = await Assert.ThrowsAsync<ApiException>(() => h.Api.GetStatusAsync(h.Api.CaptureContext()));
        Assert.Equal((int)code, error.StatusCode);
    }

    [Fact]
    public async Task AConditionalStatusReadSendsTheValidatorAndAcceptsNotModified()
    {
        using var h = new IssueHarness();
        h.Wire.Respond = _ => IssueWire.NotModified("\"st-1\"");
        var read = await h.Api.GetStatusAsync(h.Api.CaptureContext(), "\"st-1\"");
        Assert.Equal("\"st-1\"", Assert.Single(h.Wire.Calls).IfNoneMatch);
        Assert.True(read.NotModified);
        Assert.Null(read.Value);
    }

    [Fact]
    public async Task TheListAsksForOnePageOf25WithItsFilters()
    {
        using var h = new IssueHarness();
        h.Wire.Respond = _ => IssueWire.Json(IssueFixtures.Page(true, "c-2", IssueFixtures.EpisodeReport, IssueFixtures.ResolvedMovieReport));

        var page = await h.Api.ListAsync("open", "ser 1/a", "c-1");

        var call = Assert.Single(h.Wire.Calls);
        Assert.Equal(HttpMethod.Get, call.Method);
        Assert.Equal("/api/v2/issues?status=open&content_id=ser%201%2Fa&cursor=c-1&limit=25", call.PathAndQuery);
        Assert.Equal("profile-a", call.ProfileId);
        Assert.Equal(["rep-1", "rep-2"], page.Items.Select(report => report.Id));
        Assert.Equal("c-2", page.NextCursor);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("all")]
    public async Task EveryStatusSendsNoStatusFilter(string? status)
    {
        using var h = new IssueHarness();
        h.Wire.Respond = _ => IssueWire.Json(IssueFixtures.Page(false, null));
        var page = await h.Api.ListAsync(status);
        Assert.Equal("/api/v2/issues?limit=25", Assert.Single(h.Wire.Calls).PathAndQuery);
        Assert.Empty(page.Items);
        Assert.Null(page.NextCursor);
    }

    [Fact]
    public async Task ACursorWithoutHasMoreEndsTheList()
    {
        using var h = new IssueHarness();
        h.Wire.Respond = _ => IssueWire.Json(IssueFixtures.Page(false, "stale", IssueFixtures.ResolvedMovieReport));
        Assert.Null((await h.Api.ListAsync()).NextCursor);
    }

    [Fact]
    public void PagingStopsWhenACursorRepeats()
    {
        var visited = new List<string> { "c-1", "c-2" };
        Assert.Equal("c-3", IssuesApi.NextPageCursor(new([], "c-3"), visited));
        Assert.Null(IssuesApi.NextPageCursor(new([], "c-1"), visited));
        Assert.Null(IssuesApi.NextPageCursor(new([], "c-2"), visited));
        Assert.Null(IssuesApi.NextPageCursor(new([], null), visited));
    }

    [Fact]
    public async Task OneReportReadsWithItsVersionAndTimeline()
    {
        using var h = new IssueHarness();
        h.Wire.Respond = _ => IssueWire.Json(IssueFixtures.EpisodeReport);

        var report = await h.Api.GetAsync("rep/1");

        Assert.Equal("/api/v2/issues/rep%2F1", Assert.Single(h.Wire.Calls).PathAndQuery);
        Assert.Equal("rep-1", report.Id);
        Assert.Equal("iss-9", report.IssueId);
        Assert.Equal("open", report.Status);
        Assert.Equal("subtitles", report.Category);
        Assert.False(report.Receipt);
        var target = report.Target!;
        Assert.Equal(("episode", "ep-3", "ser-1"), (target.Kind, target.ContentId, target.SeriesId));
        Assert.Equal(1L, target.SeasonNumber);
        Assert.Equal(3L, target.EpisodeNumber);
        Assert.Equal(2022L, target.Year);
        Assert.Equal(("Severance", "In Perpetuity"), (target.Title, target.EpisodeTitle));
        var version = report.Version!;
        Assert.Equal("f-77", version.FileId);
        Assert.Equal("Director's Cut · 2160p HDR · HEVC", version.Label);
        Assert.True(version.Hdr);
        Assert.Equal(("2160p", "hevc", "Director's Cut", "directors-cut"), (version.Resolution, version.VideoCodec, version.Edition, version.EditionKey));
        Assert.Equal(1L, version.PartIndex);
        Assert.Equal(2L, version.PartTotal);
        Assert.Equal("Subtitles drift after the opening.", report.Description);
        Assert.Equal(754000L, report.PositionMs);
        Assert.True(report.PlaybackAttached);
        Assert.Equal(new DateTimeOffset(2026, 11, 29, 10, 0, 0, TimeSpan.Zero), report.CreatedAt);
        Assert.Equal(new DateTimeOffset(2026, 11, 29, 11, 30, 0, TimeSpan.Zero), report.UpdatedAt);
        Assert.Null(report.ResolvedAt);
        Assert.Equal(["a-1", "a-2", "a-3"], report.Activity!.Select(entry => entry.Id));
        var comment = report.Activity[1];
        Assert.Equal(("comment", "admin", "Mark", "Looking into it."), (comment.Kind, comment.Author, comment.AuthorName, comment.Body));
        var change = report.Activity[2];
        Assert.Equal(("status", "system", "open", "resolved"), (change.Kind, change.Author, change.StatusFrom, change.StatusTo));
    }

    [Fact]
    public async Task AReportForAllVersionsAndAReceiptRead()
    {
        using var h = new IssueHarness();
        h.Wire.Respond = request => IssueWire.Json(request.RequestUri!.AbsolutePath.EndsWith("rep-2")
            ? IssueFixtures.ResolvedMovieReport : IssueFixtures.ReceiptReport);

        var resolved = await h.Api.GetAsync("rep-2");
        Assert.Null(resolved.Version);
        Assert.Equal("Replaced the file.", resolved.ResolutionNote);
        Assert.Equal(new DateTimeOffset(2026, 11, 21, 9, 0, 0, TimeSpan.Zero), resolved.ResolvedAt);
        Assert.Null(resolved.Activity);
        Assert.Null(resolved.PositionMs);

        var receipt = await h.Api.GetAsync("rep-3");
        Assert.True(receipt.Receipt);
        Assert.Equal("", receipt.Target!.ContentId);
        Assert.Null(receipt.Target.Title);
        Assert.Null(receipt.Version);
        Assert.Null(receipt.Activity);
    }

    [Fact]
    public async Task AReadThatFinishesAfterAProfileSwitchIsNotHandedToTheNewProfile()
    {
        using var h = new IssueHarness();
        h.Wire.Respond = _ =>
        {
            h.Client.SetProfile("profile-b");
            return IssueWire.Json(IssueFixtures.EpisodeReport);
        };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => h.Api.GetAsync("rep-1"));
    }

    [Fact]
    public async Task CreateSendsEverySetFieldAndLeavesOutTheRest()
    {
        using var h = new IssueHarness();
        IssueReportsChange? change = null;
        h.Api.ReportsChanged += value => change = value;
        h.Wire.Respond = _ => IssueWire.Json(IssueFixtures.EpisodeReport, HttpStatusCode.Created);

        var report = await h.Api.CreateAsync(new IssueReportCreateBody
        {
            SubmissionId = "5f2b0c9e-1d4a-4f7b-9c1e-0a2b3c4d5e6f",
            Target = new() { Kind = "episode", ContentId = "ep-3" },
            Category = "subtitles",
            Description = "Subtitles drift after the opening.",
            MediaFileId = "f-77",
            PositionMs = 754000,
            PlaybackSessionId = "sess-1",
            ClientObservations = new() { SubtitleDelayMs = -250, DroppedFrames = 12, DecodeEngine = "d3d11va" },
        });

        var call = Assert.Single(h.Wire.Calls);
        Assert.Equal(HttpMethod.Post, call.Method);
        Assert.Equal("/api/v2/issues", call.PathAndQuery);
        Assert.Equal("profile-a", call.ProfileId);
        Assert.Equal("""{"submission_id":"5f2b0c9e-1d4a-4f7b-9c1e-0a2b3c4d5e6f","target":{"kind":"episode","content_id":"ep-3"},"category":"subtitles","description":"Subtitles drift after the opening.","media_file_id":"f-77","position_ms":754000,"playback_session_id":"sess-1","client_observations":{"subtitle_delay_ms":-250,"dropped_frames":12,"decode_engine":"d3d11va"}}""",
            call.Body);
        Assert.Equal("rep-1", report.Id);
        Assert.Equal(new IssueReportsChange("rep-1", report, false), change);
    }

    [Fact]
    public async Task AMinimalCreateForAllVersionsSendsOnlyTheRequiredFields()
    {
        using var h = new IssueHarness();
        h.Wire.Respond = _ => IssueWire.Json(IssueFixtures.ResolvedMovieReport, HttpStatusCode.Created);
        await h.Api.CreateAsync(new IssueReportCreateBody
        {
            SubmissionId = "sub-1",
            Target = new() { Kind = "movie", ContentId = "mov-1917" },
            Category = "video",
        });
        Assert.Equal("""{"submission_id":"sub-1","target":{"kind":"movie","content_id":"mov-1917"},"category":"video"}""",
            Assert.Single(h.Wire.Calls).Body);
    }

    [Fact]
    public async Task ARetriedCreateReusesItsSubmissionId()
    {
        using var h = new IssueHarness();
        var answers = new Queue<HttpResponseMessage>([
            IssueWire.Problem(HttpStatusCode.BadGateway, "bad_gateway"),
            IssueWire.Json(IssueFixtures.ResolvedMovieReport, HttpStatusCode.Created)]);
        h.Wire.Respond = _ => answers.Dequeue();
        var body = new IssueReportCreateBody { SubmissionId = IssuesApi.NewSubmissionId(), Target = new() { Kind = "movie", ContentId = "m" }, Category = "video" };

        await Assert.ThrowsAsync<ApiException>(() => h.Api.CreateAsync(body));
        await h.Api.CreateAsync(body);

        var ids = h.Wire.Calls.Select(call => JsonDocument.Parse(call.Body!).RootElement.GetProperty("submission_id").GetString()).ToList();
        Assert.Equal(2, ids.Count);
        Assert.True(Guid.TryParse(ids[0], out _));
        Assert.Equal(ids[0], ids[1]);
        Assert.NotEqual(IssuesApi.NewSubmissionId(), IssuesApi.NewSubmissionId());
    }

    [Fact]
    public async Task ACreateWithoutASubmissionIdIsNeverSent()
    {
        using var h = new IssueHarness();
        await Assert.ThrowsAsync<ArgumentException>(() => h.Api.CreateAsync(new IssueReportCreateBody { Category = "video" }));
        Assert.Empty(h.Wire.Calls);
    }

    [Fact]
    public async Task AWriteStartedForOneProfileIsNeverSentForAnother()
    {
        using var h = new IssueHarness();
        var owner = h.Api.CaptureIdentityContext();
        h.Client.SetProfile("profile-b");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => h.Api.CreateAsync(
            new IssueReportCreateBody { SubmissionId = "s", Target = new() { Kind = "movie", ContentId = "m" }, Category = "video" }, owner));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => h.Api.CommentAsync("rep-1", "hi", owner));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => h.Api.ResolveAsync("rep-1", owner));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => h.Api.ReopenAsync("rep-1", owner));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => h.Api.WithdrawAsync("rep-1", owner));
        Assert.Empty(h.Wire.Calls);
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound, "not_found", null, IssueCreateRefusal.Unavailable)]
    [InlineData(HttpStatusCode.Conflict, "capability_disabled", null, IssueCreateRefusal.Disabled)]
    [InlineData(HttpStatusCode.Forbidden, "capability_disabled", null, IssueCreateRefusal.Disabled)]
    [InlineData(HttpStatusCode.TooManyRequests, "rate_limited", 3600, IssueCreateRefusal.Later)]
    [InlineData(HttpStatusCode.TooManyRequests, "rate_limited", 0, IssueCreateRefusal.Later)]
    [InlineData(HttpStatusCode.TooManyRequests, "rate_limited", null, IssueCreateRefusal.Quota)]
    [InlineData(HttpStatusCode.Conflict, "conflict", null, null)]
    [InlineData(HttpStatusCode.UnprocessableEntity, "validation_failed", null, null)]
    [InlineData(HttpStatusCode.InternalServerError, "internal", null, null)]
    public async Task CreateRefusalsMapAsTheReportDialogExplainsThem(HttpStatusCode code, string type, int? retryAfter, IssueCreateRefusal? expected)
    {
        using var h = new IssueHarness();
        h.Wire.Respond = _ => IssueWire.Problem(code, type, "server words", retryAfter is { } seconds ? TimeSpan.FromSeconds(seconds) : null);
        var changes = 0;
        h.Api.ReportsChanged += _ => changes++;

        var error = await Assert.ThrowsAsync<ApiException>(() => h.Api.CreateAsync(
            new IssueReportCreateBody { SubmissionId = "s", Target = new() { Kind = "movie", ContentId = "m" }, Category = "video" }));

        Assert.Equal(expected, IssuesApi.CreateRefusal(error));
        Assert.Equal(0, changes);
    }

    [Fact]
    public void OnlyServerRefusalsAreCreateRefusals()
    {
        Assert.Null(IssuesApi.CreateRefusal(new HttpRequestException("offline")));
        Assert.Null(IssuesApi.CreateRefusal(new TaskCanceledException()));
    }

    [Fact]
    public async Task ACommentPostsItsBodyAndAsksForTheReportToBeReadAgain()
    {
        using var h = new IssueHarness();
        var changes = new List<IssueReportsChange>();
        h.Api.ReportsChanged += changes.Add;
        h.Wire.Respond = _ => IssueWire.Json(IssueFixtures.CommentEntry, HttpStatusCode.Created);

        var entry = await h.Api.CommentAsync("rep-1", "Still happens.");

        var call = Assert.Single(h.Wire.Calls);
        Assert.Equal(HttpMethod.Post, call.Method);
        Assert.Equal("/api/v2/issues/rep-1/comments", call.PathAndQuery);
        Assert.Equal("""{"body":"Still happens."}""", call.Body);
        Assert.Equal(("a-9", "comment", "you", "Still happens."), (entry.Id, entry.Kind, entry.Author, entry.Body));
        Assert.Equal([new IssueReportsChange("rep-1", null, false)], changes);
    }

    [Fact]
    public async Task ACommentSaysTheViewerWasToldItIsSharedOnlyWhenTheCallerSaysSo()
    {
        using var h = new IssueHarness();
        h.Wire.Respond = _ => IssueWire.Json(IssueFixtures.CommentEntry, HttpStatusCode.Created);

        await h.Api.CommentAsync("rep-1", "Shared.", trackerDisclosureShown: true);
        await h.Api.CommentAsync("rep-1", "Plain.", trackerDisclosureShown: false);

        Assert.Equal(["""{"body":"Shared.","tracker_disclosure_shown":true}""", """{"body":"Plain."}"""], h.Wire.Calls.Select(call => call.Body));
    }

    [Theory]
    [InlineData("resolve")]
    [InlineData("reopen")]
    public async Task ResolveAndReopenAreBodylessPostsAnsweredWithTheReport(string action)
    {
        using var h = new IssueHarness();
        var changes = new List<IssueReportsChange>();
        h.Api.ReportsChanged += changes.Add;
        h.Wire.Respond = _ => IssueWire.Json(IssueFixtures.ResolvedMovieReport);

        var report = action == "resolve" ? await h.Api.ResolveAsync("rep-2") : await h.Api.ReopenAsync("rep-2");

        var call = Assert.Single(h.Wire.Calls);
        Assert.Equal(HttpMethod.Post, call.Method);
        Assert.Equal($"/api/v2/issues/rep-2/{action}", call.PathAndQuery);
        Assert.False(call.HadContent);
        Assert.Equal("rep-2", report.Id);
        Assert.Equal([new IssueReportsChange("rep-2", report, false)], changes);
    }

    [Fact]
    public async Task AReopenConflictIsRecognisedAndStillRefreshes()
    {
        using var h = new IssueHarness();
        var changes = new List<IssueReportsChange>();
        h.Api.ReportsChanged += changes.Add;
        h.Wire.Respond = _ => IssueWire.Problem(HttpStatusCode.Conflict, "conflict", "Another open issue covers this.");

        var error = await Assert.ThrowsAsync<ApiException>(() => h.Api.ReopenAsync("rep-2"));

        Assert.True(IssuesApi.IsReopenConflict(error));
        Assert.Equal([new IssueReportsChange("rep-2", null, false)], changes);
        using var english = AppStrings.UseForCurrentFlow(IssueLocales.English);
        Assert.Equal("Another open issue already covers this.", IssueText.ReopenErrorText(error));
    }

    [Fact]
    public async Task ARefusedActionStillAsksForTheReportToBeReadAgain()
    {
        using var h = new IssueHarness();
        var changes = new List<IssueReportsChange>();
        h.Api.ReportsChanged += changes.Add;
        h.Wire.Respond = _ => IssueWire.Problem(HttpStatusCode.TooManyRequests, "rate_limited", "Daily limit reached.", TimeSpan.FromHours(1));

        var error = await Assert.ThrowsAsync<ApiException>(() => h.Api.ResolveAsync("rep-2"));
        await Assert.ThrowsAsync<ApiException>(() => h.Api.CommentAsync("rep-2", "x"));

        Assert.Equal(2, changes.Count);
        Assert.All(changes, change => Assert.Equal(new IssueReportsChange("rep-2", null, false), change));
        Assert.False(IssuesApi.IsReopenConflict(error));
    }

    [Fact]
    public async Task WithdrawIsABodylessDeleteThatRemovesTheReport()
    {
        using var h = new IssueHarness();
        var changes = new List<IssueReportsChange>();
        h.Api.ReportsChanged += changes.Add;
        h.Wire.Respond = _ => new HttpResponseMessage(HttpStatusCode.NoContent);

        await h.Api.WithdrawAsync("rep 2");

        var call = Assert.Single(h.Wire.Calls);
        Assert.Equal(HttpMethod.Delete, call.Method);
        Assert.Equal("/api/v2/issues/rep%202", call.PathAndQuery);
        Assert.False(call.HadContent);
        Assert.Equal([new IssueReportsChange("rep 2", null, true)], changes);
    }

    [Fact]
    public async Task ARefusedWithdrawKeepsTheReport()
    {
        using var h = new IssueHarness();
        var changes = new List<IssueReportsChange>();
        h.Api.ReportsChanged += changes.Add;
        h.Wire.Respond = _ => IssueWire.Problem(HttpStatusCode.NotFound, "not_found", "Issue report not found.");

        var error = await Assert.ThrowsAsync<ApiException>(() => h.Api.WithdrawAsync("rep-2"));

        Assert.True(IssuesApi.IsNotFound(error));
        Assert.Equal([new IssueReportsChange("rep-2", null, false)], changes);
    }
}
