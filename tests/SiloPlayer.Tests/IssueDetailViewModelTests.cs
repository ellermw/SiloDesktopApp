using System.Net;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Services;
using SiloPlayer.ViewModels;

namespace SiloPlayer.Tests;

/// <summary>One of the viewer's issues (WebUI <c>pages/IssueDetail.tsx</c> and <c>useIssueReportAction</c> at bc17dc056).</summary>
public sealed class IssueDetailViewModelTests
{
    private sealed record Setup(IssueHarness Harness, IssueStatusStore Status, IssueDetailViewModel Model, List<TimeSpan> Delays) : IDisposable
    {
        public void Dispose() { Status.Dispose(); Harness.Dispose(); }
    }

    private static Setup Create(Func<HttpRequestMessage, HttpResponseMessage> respond)
    {
        var harness = new IssueHarness();
        harness.Wire.Respond = request => request.RequestUri!.AbsolutePath == "/api/v2/issues/status"
            ? IssueWire.Json(IssueFixtures.StatusAvailable) : respond(request);
        var status = new IssueStatusStore(harness.Api, harness.Client);
        var delays = new List<TimeSpan>();
        return new(harness, status, new IssueDetailViewModel(harness.Api, status, (delay, _) => { delays.Add(delay); return Task.CompletedTask; }), delays);
    }

    private static IEnumerable<IssueCall> Reads(Setup s, string id) =>
        s.Harness.Wire.Calls.Where(call => call.Method == HttpMethod.Get && call.PathAndQuery == "/api/v2/issues/" + id);

    [Fact]
    public async Task LoadReadsTheReport()
    {
        using var s = Create(_ => IssueWire.Json(IssueFixtures.EpisodeReport));
        await s.Model.LoadAsync("rep-1");
        Assert.Equal("rep-1", s.Model.Report!.Id);
        Assert.False(s.Model.IsLoading);
        Assert.Equal(IssueDetailLoadError.None, s.Model.LoadError);
        Assert.False(s.Model.IsClosed);
    }

    [Fact]
    public async Task AMissingIssueIsNotFoundAndNotRetried()
    {
        using var s = Create(_ => IssueWire.Problem(HttpStatusCode.NotFound, "not_found", "Issue report not found."));
        await s.Model.LoadAsync("gone");
        Assert.Null(s.Model.Report);
        Assert.Equal(IssueDetailLoadError.NotFound, s.Model.LoadError);
        Assert.Empty(s.Delays);
        Assert.Single(Reads(s, "gone"));
    }

    [Fact]
    public async Task AFailedLoadIsTriedOnceMoreThenOffersTryAgain()
    {
        var fail = true;
        using var s = Create(_ => fail ? IssueWire.Problem(HttpStatusCode.InternalServerError, "internal") : IssueWire.Json(IssueFixtures.EpisodeReport));
        await s.Model.LoadAsync("rep-1");
        Assert.Equal(IssueDetailLoadError.Failed, s.Model.LoadError);
        Assert.Equal([TimeSpan.FromSeconds(1)], s.Delays);
        Assert.Equal(2, Reads(s, "rep-1").Count());

        fail = false;
        await s.Model.RetryAsync();
        Assert.Equal(IssueDetailLoadError.None, s.Model.LoadError);
        Assert.Equal("rep-1", s.Model.Report!.Id);
    }

    [Fact]
    public async Task CommentsShowOnlyWhileReportingTakesThemAndNotOnAReceipt()
    {
        using var s = Create(request => IssueWire.Json(request.RequestUri!.AbsolutePath.EndsWith("rep-3") ? IssueFixtures.ReceiptReport : IssueFixtures.EpisodeReport));
        await s.Status.GetAsync();
        await s.Model.LoadAsync("rep-1");
        Assert.True(s.Model.CommentsAllowed);
        await s.Model.LoadAsync("rep-3");
        Assert.False(s.Model.CommentsAllowed);

        s.Harness.Wire.Respond = request => request.RequestUri!.AbsolutePath == "/api/v2/issues/status"
            ? IssueWire.Json(IssueFixtures.StatusAvailable.Replace("\"comments_supported\":true", "\"comments_supported\":false"))
            : IssueWire.Json(IssueFixtures.EpisodeReport);
        await s.Status.GetFreshAsync();
        await s.Model.LoadAsync("rep-1");
        Assert.False(s.Model.CommentsAllowed);
    }

    [Theory]
    [InlineData("", false, false)]
    [InlineData("   \n ", false, false)]
    [InlineData("Still happens.", true, false)]
    public void CommentRules(string text, bool canSend, bool tooLong)
    {
        Assert.Equal(canSend, IssueDetailViewModel.CanSendComment(text));
        Assert.Equal(tooLong, IssueDetailViewModel.CommentTooLong(text));
    }

    [Fact]
    public void ACommentOverTwoThousandCharactersIsTooLong()
    {
        Assert.True(IssueDetailViewModel.CanSendComment(new string('a', 2000)));
        Assert.False(IssueDetailViewModel.CommentTooLong(new string('a', 2000)));
        Assert.True(IssueDetailViewModel.CommentTooLong(new string('a', 2001)));
        Assert.False(IssueDetailViewModel.CanSendComment(new string('a', 2001)));
        using var _ = AppStrings.UseForCurrentFlow(IssueLocales.English);
        Assert.Equal("Keep it under 2000 characters.", AppStrings.Get("web.issues.report.noteTooLong", new Dictionary<string, object?> { ["max"] = 2000 }));
    }

    [Fact]
    public async Task ACommentIsSentTrimmedThenTheReportIsReadAgain()
    {
        using var s = Create(request => request.Method == HttpMethod.Post
            ? IssueWire.Json(IssueFixtures.CommentEntry, HttpStatusCode.Created) : IssueWire.Json(IssueFixtures.EpisodeReport));
        await s.Model.LoadAsync("rep-1");

        var outcome = await s.Model.CommentAsync("  Still happens.  \n");
        await s.Model.PendingRefresh;

        Assert.True(outcome.Succeeded);
        Assert.Equal("", outcome.Message);
        Assert.Equal("""{"body":"Still happens."}""", s.Harness.Wire.Calls.Single(call => call.Method == HttpMethod.Post).Body);
        Assert.Equal(2, Reads(s, "rep-1").Count());
        Assert.False(s.Model.IsActionPending);
    }

    [Fact]
    public async Task ACommentOnAReportSharedWithTheTrackerCarriesTheDisclosureFlag()
    {
        using var s = Create(request => request.Method == HttpMethod.Post
            ? IssueWire.Json(IssueFixtures.CommentEntry, HttpStatusCode.Created) : IssueWire.Json(IssueFixtures.EpisodeReportSharedComments));
        await s.Model.LoadAsync("rep-1");
        Assert.True(s.Model.Report!.CommentsSharedWithTracker);

        var outcome = await s.Model.CommentAsync("Still happens.");
        await s.Model.PendingRefresh;

        Assert.True(outcome.Succeeded);
        Assert.Equal("""{"body":"Still happens.","tracker_disclosure_shown":true}""", s.Harness.Wire.Calls.Single(call => call.Method == HttpMethod.Post).Body);
    }

    [Fact]
    public async Task ARefusedCommentToastsTheServersWordsAndStillRereads()
    {
        using var s = Create(request => request.Method == HttpMethod.Post
            ? IssueWire.Problem(HttpStatusCode.TooManyRequests, "rate_limited", "This issue has too many comments.")
            : IssueWire.Json(IssueFixtures.EpisodeReport));
        await s.Model.LoadAsync("rep-1");
        var outcome = await s.Model.CommentAsync("again");
        await s.Model.PendingRefresh;
        Assert.False(outcome.Succeeded);
        Assert.Equal("This issue has too many comments.", outcome.Message);
        Assert.Equal(2, Reads(s, "rep-1").Count());
    }

    [Fact]
    public async Task FixedForMeThanksTheViewerAndShowsTheAnsweredReport()
    {
        using var _ = AppStrings.UseForCurrentFlow(IssueLocales.English);
        using var s = Create(request => request.Method == HttpMethod.Post
            ? IssueWire.Json(IssueFixtures.EpisodeReport.Replace("\"status\":\"open\"", "\"status\":\"resolved\""))
            : IssueWire.Json(IssueFixtures.EpisodeReport));
        await s.Model.LoadAsync("rep-1");
        var states = new List<bool>();
        s.Model.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(s.Model.IsActionPending)) states.Add(s.Model.IsActionPending); };

        var outcome = await s.Model.ResolveAsync();

        Assert.True(outcome.Succeeded);
        Assert.Equal("Thanks. We let the admins know.", outcome.Message);
        Assert.Equal("/api/v2/issues/rep-1/resolve", s.Harness.Wire.Calls.Single(call => call.Method == HttpMethod.Post).PathAndQuery);
        Assert.Equal([true, false], states);
        await s.Model.PendingRefresh;
        Assert.Equal(2, Reads(s, "rep-1").Count());
    }

    [Fact]
    public async Task ReopenSaysSoAndAConflictSaysAnotherIssueCoversIt()
    {
        using var _ = AppStrings.UseForCurrentFlow(IssueLocales.English);
        var conflict = false;
        using var s = Create(request => request.Method == HttpMethod.Post
            ? conflict ? IssueWire.Problem(HttpStatusCode.Conflict, "conflict", "covered") : IssueWire.Json(IssueFixtures.EpisodeReport)
            : IssueWire.Json(IssueFixtures.ResolvedMovieReport.Replace("rep-2", "rep-1")));
        await s.Model.LoadAsync("rep-1");
        Assert.True(s.Model.IsClosed);

        var reopened = await s.Model.ReopenAsync();
        Assert.True(reopened.Succeeded);
        Assert.Equal("Issue reopened", reopened.Message);

        await s.Model.PendingRefresh;
        conflict = true;
        var refused = await s.Model.ReopenAsync();
        Assert.False(refused.Succeeded);
        Assert.Equal("Another open issue already covers this.", refused.Message);
        await s.Model.PendingRefresh;
        Assert.Equal(3, Reads(s, "rep-1").Count());
    }

    [Fact]
    public async Task AnActionFailureWithoutServerWordsReadsSomethingWentWrong()
    {
        using var _ = AppStrings.UseForCurrentFlow(IssueLocales.English);
        using var s = Create(request => request.Method == HttpMethod.Post
            ? new HttpResponseMessage(HttpStatusCode.BadGateway) { Content = new StringContent("upstream") }
            : IssueWire.Json(IssueFixtures.EpisodeReport));
        await s.Model.LoadAsync("rep-1");
        var outcome = await s.Model.ResolveAsync();
        Assert.Equal("Something went wrong. Try again.", outcome.Message);
    }

    [Fact]
    public async Task WithdrawRemovesTheIssueWithoutRereadingIt()
    {
        using var _ = AppStrings.UseForCurrentFlow(IssueLocales.English);
        using var s = Create(request => request.Method == HttpMethod.Delete ? new HttpResponseMessage(HttpStatusCode.NoContent) : IssueWire.Json(IssueFixtures.EpisodeReport));
        await s.Model.LoadAsync("rep-1");

        var outcome = await s.Model.WithdrawAsync();
        await s.Model.PendingRefresh;

        Assert.True(outcome.Succeeded && outcome.Withdrawn);
        Assert.Equal("Issue withdrawn", outcome.Message);
        Assert.Single(Reads(s, "rep-1"));
        Assert.Equal("/api/v2/issues/rep-1", s.Harness.Wire.Calls.Single(call => call.Method == HttpMethod.Delete).PathAndQuery);
    }

    [Fact]
    public async Task ARefusedWithdrawKeepsTheIssueAndRereadsIt()
    {
        using var s = Create(request => request.Method == HttpMethod.Delete
            ? IssueWire.Problem(HttpStatusCode.Conflict, "conflict", "This issue can't be withdrawn now.")
            : IssueWire.Json(IssueFixtures.EpisodeReport));
        await s.Model.LoadAsync("rep-1");
        var outcome = await s.Model.WithdrawAsync();
        await s.Model.PendingRefresh;
        Assert.False(outcome.Succeeded || outcome.Withdrawn);
        Assert.Equal("This issue can't be withdrawn now.", outcome.Message);
        Assert.Equal(2, Reads(s, "rep-1").Count());
        Assert.NotNull(s.Model.Report);
    }

    [Fact]
    public async Task ARereadThatFailsKeepsTheIssueButOneThatIsGoneIsNotKept()
    {
        var answer = (HttpStatusCode?)null;
        using var s = Create(_ => answer is { } code ? IssueWire.Problem(code, code == HttpStatusCode.NotFound ? "not_found" : "internal") : IssueWire.Json(IssueFixtures.EpisodeReport));
        await s.Model.LoadAsync("rep-1");
        answer = HttpStatusCode.InternalServerError;
        await s.Model.RefreshAsync();
        Assert.NotNull(s.Model.Report);
        Assert.Equal(IssueDetailLoadError.None, s.Model.LoadError);

        answer = HttpStatusCode.NotFound;
        await s.Model.RefreshAsync();
        Assert.Null(s.Model.Report);
        Assert.Equal(IssueDetailLoadError.NotFound, s.Model.LoadError);
    }

    [Fact]
    public async Task ASecondActionWhileOneRunsIsIgnored()
    {
        var hold = new TaskCompletionSource();
        using var s = Create(_ => IssueWire.Json(IssueFixtures.EpisodeReport));
        await s.Model.LoadAsync("rep-1");
        s.Harness.Wire.RespondAsync = async request =>
        {
            if (request.Method == HttpMethod.Post) await hold.Task;
            return request.RequestUri!.AbsolutePath == "/api/v2/issues/status" ? IssueWire.Json(IssueFixtures.StatusAvailable) : IssueWire.Json(IssueFixtures.EpisodeReport);
        };
        var first = s.Model.ResolveAsync();
        Assert.True(s.Model.IsActionPending);
        var second = await s.Model.ReopenAsync();
        Assert.False(second.Succeeded);
        Assert.Equal("", second.Message);
        hold.SetResult();
        Assert.True((await first).Succeeded);
        Assert.Single(s.Harness.Wire.Calls.Where(call => call.Method == HttpMethod.Post));
    }

    [Fact]
    public async Task AnAnswerForAnIssueTheViewerLeftIsDropped()
    {
        var hold = new TaskCompletionSource();
        using var s = Create(_ => IssueWire.Json(IssueFixtures.EpisodeReport));
        s.Harness.Wire.RespondAsync = async _ => { await hold.Task; return IssueWire.Json(IssueFixtures.EpisodeReport); };
        var load = s.Model.LoadAsync("rep-1");
        s.Model.Close();
        hold.SetResult();
        await load;
        Assert.Null(s.Model.Report);
    }
}
