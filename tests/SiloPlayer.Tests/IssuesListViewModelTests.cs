using System.Net;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Models.Issues;
using SiloPlayer.Core.Services;
using SiloPlayer.ViewModels;

namespace SiloPlayer.Tests;

/// <summary>
/// The viewer's Issues page (WebUI <c>pages/Issues.tsx</c>, <c>useMyIssueReports</c> and <c>RequireIssuesEnabled</c> at bc17dc056):
/// filter, paging, the empty/error states, the retry rule and the page gate.
/// </summary>
public sealed class IssuesListViewModelTests
{
    private static string Report(string id, string status = "open", string created = "2026-11-29T10:00:00Z") =>
        IssueFixtures.ResolvedMovieReport.Replace("\"rep-2\"", $"\"{id}\"").Replace("\"resolved\"", $"\"{status}\"")
            .Replace("2026-11-20T08:00:00Z", created);

    private static (IssueHarness Harness, IssuesListViewModel Model, IssueClock Clock, List<TimeSpan> Delays) Create(
        Func<HttpRequestMessage, HttpResponseMessage> respond)
    {
        var harness = new IssueHarness();
        harness.Wire.Respond = respond;
        var clock = new IssueClock();
        var delays = new List<TimeSpan>();
        return (harness, new IssuesListViewModel(harness.Api, clock, (delay, _) => { delays.Add(delay); return Task.CompletedTask; }), clock, delays);
    }

    [Fact]
    public async Task TheFirstVisitReadsAllReportsAPageOf25AndOffersLoadMore()
    {
        var (h, model, _, _) = Create(_ => IssueWire.Json(IssueFixtures.Page(true, "c-2", Report("a"), Report("b"))));
        using var _h = h;
        Assert.Equal("all", model.Filter);

        await model.EnsureLoadedAsync();

        Assert.Equal("/api/v2/issues?limit=25", Assert.Single(h.Wire.Calls).PathAndQuery);
        Assert.Equal(["a", "b"], model.Rows.Select(row => row.Id));
        Assert.True(model.HasMore);
        Assert.False(model.IsLoading);
        Assert.False(model.LoadFailed);
        Assert.False(model.IsEmpty);
    }

    [Fact]
    public async Task LoadMoreAppendsTheNextPageAndStopsAtTheEnd()
    {
        var (h, model, _, _) = Create(request => request.RequestUri!.Query.Contains("cursor=c-2")
            ? IssueWire.Json(IssueFixtures.Page(false, null, Report("c")))
            : IssueWire.Json(IssueFixtures.Page(true, "c-2", Report("a"), Report("b"))));
        using var _h = h;
        await model.EnsureLoadedAsync();
        var states = new List<bool>();
        model.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(model.IsLoadingMore)) states.Add(model.IsLoadingMore); };

        await model.LoadMoreAsync();

        Assert.Equal("/api/v2/issues?cursor=c-2&limit=25", h.Wire.Calls[1].PathAndQuery);
        Assert.Equal(["a", "b", "c"], model.Rows.Select(row => row.Id));
        Assert.False(model.HasMore);
        Assert.Equal([true, false], states);
        await model.LoadMoreAsync();
        Assert.Equal(2, h.Wire.Calls.Count);
    }

    [Fact]
    public async Task PagingStopsWhenTheServerRepeatsACursor()
    {
        var (h, model, _, _) = Create(request => request.RequestUri!.Query.Contains("cursor=")
            ? IssueWire.Json(IssueFixtures.Page(true, "c-2", Report("c")))
            : IssueWire.Json(IssueFixtures.Page(true, "c-2", Report("a"))));
        using var _h = h;
        await model.EnsureLoadedAsync();
        await model.LoadMoreAsync();

        Assert.False(model.HasMore);
        Assert.Equal(["a", "c"], model.Rows.Select(row => row.Id));
    }

    [Theory]
    [InlineData("open")]
    [InlineData("resolved")]
    [InlineData("dismissed")]
    public async Task AStatusFilterIsSentAndReplacesTheRows(string filter)
    {
        var (h, model, _, _) = Create(request => request.RequestUri!.Query.Contains("status=")
            ? IssueWire.Json(IssueFixtures.Page(false, null, Report("f", filter)))
            : IssueWire.Json(IssueFixtures.Page(false, null, Report("a"), Report("b"))));
        using var _h = h;
        await model.EnsureLoadedAsync();

        await model.SetFilterAsync(filter);

        Assert.Equal(filter, model.Filter);
        Assert.Equal($"/api/v2/issues?status={filter}&limit=25", h.Wire.Calls[1].PathAndQuery);
        Assert.Equal(["f"], model.Rows.Select(row => row.Id));
        await model.SetFilterAsync(filter);
        Assert.Equal(2, h.Wire.Calls.Count);
        await model.SetFilterAsync("all");
        Assert.Equal("/api/v2/issues?limit=25", h.Wire.Calls[2].PathAndQuery);
    }

    [Theory]
    [InlineData(null, "all")]
    [InlineData("", "all")]
    [InlineData("archived", "all")]
    [InlineData("open", "open")]
    [InlineData("resolved", "resolved")]
    [InlineData("dismissed", "dismissed")]
    public void UnknownFiltersReadAsAll(string? value, string filter) => Assert.Equal(filter, IssuesListViewModel.ParseFilter(value));

    [Fact]
    public async Task EmptyUnderAllAndUnderAStatusReadDifferently()
    {
        var (h, model, _, _) = Create(_ => IssueWire.Json(IssueFixtures.Page(false, null)));
        using var _h = h;
        await model.EnsureLoadedAsync();
        Assert.True(model.IsEmpty);
        Assert.Equal("web.issues.list.empty.title", model.EmptyTitleKey);
        Assert.True(model.ShowsEmptyDetail);

        await model.SetFilterAsync("resolved");
        Assert.True(model.IsEmpty);
        Assert.Equal("web.issues.list.noMatches", model.EmptyTitleKey);
        Assert.False(model.ShowsEmptyDetail);
        Assert.False(model.HasMore);
    }

    [Fact]
    public async Task AFailedReadIsTriedOnceMoreThenShowsTheErrorAndTryAgainReadsAgain()
    {
        var fail = true;
        var (h, model, _, delays) = Create(_ => fail
            ? IssueWire.Problem(HttpStatusCode.InternalServerError, "internal", "boom")
            : IssueWire.Json(IssueFixtures.Page(false, null, Report("a"))));
        using var _h = h;

        await model.EnsureLoadedAsync();

        Assert.Equal(2, h.Wire.Calls.Count);
        Assert.Equal([TimeSpan.FromSeconds(1)], delays);
        Assert.True(model.LoadFailed);
        Assert.False(model.IsEmpty);
        Assert.False(model.IsLoading);

        fail = false;
        await model.RetryAsync();
        Assert.False(model.LoadFailed);
        Assert.Equal(["a"], model.Rows.Select(row => row.Id));
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound, "not_found")]
    [InlineData(HttpStatusCode.Forbidden, "forbidden")]
    [InlineData(HttpStatusCode.Unauthorized, "authentication_required")]
    [InlineData(HttpStatusCode.Conflict, "capability_disabled")]
    public async Task AnswersAboutTheCallerOrTheResourceAreNotRetried(HttpStatusCode code, string type)
    {
        var (h, model, _, delays) = Create(_ => IssueWire.Problem(code, type));
        using var _h = h;
        await model.EnsureLoadedAsync();
        Assert.True(model.LoadFailed);
        Assert.Empty(delays);
        Assert.Single(h.Wire.Calls.Where(call => call.PathAndQuery.StartsWith("/api/v2/issues?", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task ReportingTurnedOffAsksThePageToReadTheStatusAgain()
    {
        var (h, model, _, _) = Create(_ => IssueWire.Problem(HttpStatusCode.Conflict, "capability_disabled", "Issues are off."));
        using var _h = h;
        var refused = 0;
        model.ReportingRefused += () => refused++;
        await model.EnsureLoadedAsync();
        Assert.Equal(1, refused);
    }

    [Fact]
    public async Task AFailedLaterPageKeepsTheRowsAndLetsLoadMoreTryAgain()
    {
        var fail = true;
        var (h, model, _, _) = Create(request => request.RequestUri!.Query.Contains("cursor=")
            ? fail ? IssueWire.Problem(HttpStatusCode.BadGateway, "bad_gateway") : IssueWire.Json(IssueFixtures.Page(false, null, Report("b")))
            : IssueWire.Json(IssueFixtures.Page(true, "c-2", Report("a"))));
        using var _h = h;
        await model.EnsureLoadedAsync();

        await model.LoadMoreAsync();
        Assert.Equal(["a"], model.Rows.Select(row => row.Id));
        Assert.True(model.HasMore);
        Assert.False(model.LoadFailed);
        Assert.False(model.IsLoadingMore);

        fail = false;
        await model.LoadMoreAsync();
        Assert.Equal(["a", "b"], model.Rows.Select(row => row.Id));
    }

    [Fact]
    public async Task AListIsFreshForThirtySecondsUnlessAReportChanged()
    {
        var (h, model, clock, _) = Create(_ => IssueWire.Json(IssueFixtures.Page(false, null, Report("a"))));
        using var _h = h;
        await model.EnsureLoadedAsync();
        clock.Advance(TimeSpan.FromSeconds(20));
        await model.EnsureLoadedAsync();
        Assert.Single(h.Wire.Calls);

        clock.Advance(TimeSpan.FromSeconds(11));
        await model.EnsureLoadedAsync();
        Assert.Equal(2, h.Wire.Calls.Count);

        model.Invalidate();
        await model.EnsureLoadedAsync();
        Assert.Equal(3, h.Wire.Calls.Count);
    }

    [Fact]
    public async Task AWriteWhileTheListIsOffScreenMakesItStale()
    {
        var (h, model, _, _) = Create(request => request.Method == HttpMethod.Post
            ? IssueWire.Json(IssueFixtures.ResolvedMovieReport)
            : IssueWire.Json(IssueFixtures.Page(false, null, Report("a"))));
        using var _h = h;
        await model.EnsureLoadedAsync();
        await model.EnsureLoadedAsync();
        Assert.Single(h.Wire.Calls);

        // The detail page resolves the issue while the retained list is not listening.
        await h.Api.ResolveAsync("a");
        await model.EnsureLoadedAsync();

        Assert.Equal(2, h.Wire.Calls.Count(call => call.Method == HttpMethod.Get));
    }

    [Fact]
    public async Task ARefreshInPlaceKeepsTheRowsUntilTheAnswerAndARefusedOneKeepsThem()
    {
        var fail = false;
        var (h, model, _, _) = Create(_ => fail
            ? IssueWire.Problem(HttpStatusCode.InternalServerError, "internal")
            : IssueWire.Json(IssueFixtures.Page(false, null, Report("a"))));
        using var _h = h;
        await model.EnsureLoadedAsync();
        fail = true;

        await model.ReloadAsync();

        Assert.Equal(["a"], model.Rows.Select(row => row.Id));
        Assert.False(model.LoadFailed);
        Assert.False(model.IsLoading);
    }

    [Fact]
    public async Task AnotherProfilesRowsAreNeverShown()
    {
        var (h, model, _, _) = Create(request => IssueWire.Json(IssueFixtures.Page(false, null,
            Report(request.Headers.GetValues("X-Profile-Id").Single() == "profile-a" ? "a" : "b"))));
        using var _h = h;
        await model.EnsureLoadedAsync();
        h.Client.SetProfile("profile-b");
        await model.EnsureLoadedAsync();
        Assert.Equal(["b"], model.Rows.Select(row => row.Id));
    }

    [Fact]
    public async Task ASkeletonShowsOnlyWhileTheFirstPageIsPending()
    {
        var gate = new TaskCompletionSource();
        var (h, model, _, _) = Create(_ => IssueWire.Json(IssueFixtures.Page(false, null, Report("a"))));
        using var _h = h;
        h.Wire.RespondAsync = async _ => { await gate.Task; return IssueWire.Json(IssueFixtures.Page(false, null, Report("a"))); };

        var load = model.EnsureLoadedAsync();
        Assert.True(model.IsLoading);
        Assert.False(model.IsEmpty);
        gate.SetResult();
        await load;
        Assert.False(model.IsLoading);
    }

    [Fact]
    public async Task OnlyTheLatestFilterWins()
    {
        var first = new TaskCompletionSource();
        var (h, model, _, _) = Create(_ => IssueWire.Json("{}"));
        using var _h = h;
        h.Wire.RespondAsync = async request =>
        {
            if (!request.RequestUri!.Query.Contains("status=")) { await first.Task; return IssueWire.Json(IssueFixtures.Page(false, null, Report("all"))); }
            return IssueWire.Json(IssueFixtures.Page(false, null, Report("open")));
        };
        var stale = model.EnsureLoadedAsync();
        await model.SetFilterAsync("open");
        first.SetResult();
        await stale;
        Assert.Equal(["open"], model.Rows.Select(row => row.Id));
        Assert.Equal("open", model.Filter);
    }
}

public sealed class IssuesPageGateTests
{
    private static (IssueHarness Harness, IssueStatusStore Store) Create(Func<HttpRequestMessage, HttpResponseMessage> respond)
    {
        var harness = new IssueHarness();
        harness.Wire.Respond = respond;
        return (harness, new IssueStatusStore(harness.Api, harness.Client));
    }

    [Theory]
    [InlineData(IssueFixtures.StatusAvailable, IssuesGateState.Open)]
    [InlineData(IssueFixtures.StatusNotAllowed, IssuesGateState.Closed)]
    [InlineData(IssueFixtures.StatusNotConfigured, IssuesGateState.Closed)]
    public async Task ThePageShowsOnlyWhileTheViewerCanReport(string json, IssuesGateState state)
    {
        var (h, store) = Create(_ => IssueWire.Json(json));
        using var _h = h; using var _s = store;
        var gate = new IssuesPageGate(store);
        var states = new List<IssuesGateState>();
        gate.Changed += () => states.Add(gate.State);

        await gate.EvaluateAsync();

        Assert.Equal(state, gate.State);
        Assert.Equal([state], states); // Loading was the state already
    }

    [Fact]
    public async Task AServerWithoutIssuesClosesThePage()
    {
        var (h, store) = Create(_ => IssueWire.Problem(HttpStatusCode.NotFound, "not_found"));
        using var _h = h; using var _s = store;
        var gate = new IssuesPageGate(store);
        await gate.EvaluateAsync();
        Assert.Equal(IssuesGateState.Closed, gate.State);
    }

    [Fact]
    public async Task AFailedStatusIsUnknownNotOffAndTryAgainReadsIt()
    {
        var fail = true;
        var (h, store) = Create(_ => fail ? IssueWire.Problem(HttpStatusCode.InternalServerError, "internal") : IssueWire.Json(IssueFixtures.StatusAvailable));
        using var _h = h; using var _s = store;
        var gate = new IssuesPageGate(store);

        await gate.EvaluateAsync();
        Assert.Equal(IssuesGateState.Failed, gate.State);
        Assert.IsType<ApiException>(gate.Error);

        fail = false;
        await gate.EvaluateAsync();
        Assert.Equal(IssuesGateState.Open, gate.State);
        Assert.Null(gate.Error);
    }

    [Fact]
    public async Task AKnownAnswerShowsAtOnceAndTurningReportingOffClosesTheOpenPage()
    {
        var json = IssueFixtures.StatusAvailable;
        var (h, store) = Create(_ => IssueWire.Json(json));
        using var _h = h; using var _s = store;
        await store.GetAsync();
        var gate = new IssuesPageGate(store);
        await gate.EvaluateAsync();
        Assert.Equal(IssuesGateState.Open, gate.State);

        json = IssueFixtures.StatusNotAllowed;
        await store.GetFreshAsync();
        gate.Follow();
        Assert.Equal(IssuesGateState.Closed, gate.State);
    }

    [Fact]
    public async Task RevalidationKeepsTheGateOpenUntilFreshStatusArrives()
    {
        var (h, store) = Create(_ => IssueWire.Json(IssueFixtures.StatusAvailable));
        using var _h = h; using var _s = store;
        var gate = new IssuesPageGate(store);
        await gate.EvaluateAsync();

        var answer = new TaskCompletionSource<HttpResponseMessage>();
        h.Wire.RespondAsync = _ => answer.Task;
        var refresh = gate.EvaluateAsync(refresh: true);
        Assert.Equal(IssuesGateState.Open, gate.State);
        answer.SetResult(IssueWire.Json(IssueFixtures.StatusNotAllowed));
        await refresh;

        Assert.Equal(2, h.Wire.Calls.Count);
        Assert.Equal(IssuesGateState.Closed, gate.State);
    }

    [Fact]
    public async Task AnAnswerReadAfterAFailureOpensThePage()
    {
        var fail = false;
        var (h, store) = Create(_ => fail ? IssueWire.Problem(HttpStatusCode.InternalServerError, "internal") : IssueWire.Json(IssueFixtures.StatusAvailable));
        using var _h = h; using var _s = store;
        await store.GetAsync();
        fail = true;
        store.Reset();
        var gate = new IssuesPageGate(store);
        await gate.EvaluateAsync();
        Assert.Equal(IssuesGateState.Failed, gate.State);

        fail = false;
        await store.GetAsync();
        fail = true;
        await gate.EvaluateAsync();
        Assert.Equal(IssuesGateState.Open, gate.State);
    }

    [Fact]
    public void ATimedOutReadSaysTheServerIsNotAnswering()
    {
        using var _ = AppStrings.UseForCurrentFlow(IssueLocales.English);
        var generic = AppStrings.Get("web.common.ui.loadError.generic");
        var timeout = AppStrings.Get("web.common.ui.loadError.timeout");
        Assert.NotEqual(generic, timeout);
        Assert.Equal(timeout, IssuesPageGate.ErrorText(new TaskCanceledException("deadline", new TimeoutException())));
        Assert.Equal(timeout, IssuesPageGate.ErrorText(new TimeoutException()));
        Assert.Equal(generic, IssuesPageGate.ErrorText(new ApiException("internal", "boom", 500)));
        Assert.Equal(generic, IssuesPageGate.ErrorText(null));
    }
}

public sealed class IssueRowTextTests
{
    [Fact]
    public void RowsReadTitleThenDetailCategoryAndDate()
    {
        using var _ = AppStrings.UseForCurrentFlow(IssueLocales.English);
        var episode = new IssueReport
        {
            Category = "subtitles", Target = new() { Kind = "episode", Title = "Severance", SeasonNumber = 1, EpisodeNumber = 3, EpisodeTitle = "In Perpetuity" },
        };
        Assert.Equal("Severance", IssueText.RowTitle(episode));
        Assert.Equal("S01E03 · In Perpetuity · Subtitles · Nov 29, 2026", IssueText.RowLine(episode, "Nov 29, 2026"));

        var movie = new IssueReport { Category = "lighting", Target = new() { Kind = "movie", Title = "1917" } };
        Assert.Equal("1917", IssueText.RowTitle(movie));
        Assert.Equal("Other · Nov 29, 2026", IssueText.RowLine(movie, "Nov 29, 2026"));

        var receipt = new IssueReport { Receipt = true, Category = "video", Target = new() { Kind = "episode", ContentId = "", SeasonNumber = 1, EpisodeNumber = 3 } };
        Assert.Equal("A title you can no longer open", IssueText.RowTitle(receipt));
        Assert.Equal("Video · Nov 29, 2026", IssueText.RowLine(receipt, "Nov 29, 2026"));

        var untitled = new IssueReport { Category = "audio", Target = new() { Kind = "season", SeasonNumber = 2 } };
        Assert.Equal("Untitled", IssueText.RowTitle(untitled));
        Assert.Equal("Season 2 · Audio · Nov 29, 2026", IssueText.RowLine(untitled, "Nov 29, 2026"));
    }
}

/// <summary>AppSidebar.tsx at bc17dc056: Issues (Flag) right after History, shown only while the viewer can report.</summary>
public sealed class IssuesSidebarSourceTests
{
    [Fact]
    public void IssuesFollowsHistoryStartsHiddenAndFollowsTheStatus()
    {
        var xaml = File.ReadAllText(Path.Combine(TestRepository.Root, "src", "SiloPlayer", "MainWindow.xaml"));
        var code = File.ReadAllText(Path.Combine(TestRepository.Root, "src", "SiloPlayer", "MainWindow.xaml.cs"));
        var history = xaml.IndexOf("Tag=\"History\"", StringComparison.Ordinal);
        var issues = xaml.IndexOf("x:Name=\"IssuesNavItem\"", StringComparison.Ordinal);
        var downloads = xaml.IndexOf("Tag=\"Downloads\"", StringComparison.Ordinal);
        Assert.True(history > 0 && issues > history && downloads > issues, "Issues sits between History and Downloads");
        Assert.Contains("x:Name=\"IssuesNavItem\" Content=\"Issues\" loc:Localized.Content=\"web.issues.sidebar.label\" Tag=\"Issues\" Visibility=\"Collapsed\"", xaml);
        Assert.Contains("\"Issues\" => \"flag\"", code);
        Assert.Contains("_issueStatus.Changed += () => DispatcherQueue.TryEnqueue(UpdateIssuesNavItem)", code);
        Assert.Contains("IssuesNavItem.Visibility = _issueStatus?.CanReport == true ? Visibility.Visible : Visibility.Collapsed;", code);
        Assert.Contains("_navigationService.Navigate<IssuesPage>();", code);
        Assert.True(File.Exists(Path.Combine(TestRepository.Root, "src", "SiloPlayer", "Assets", "Icons", "flag.svg")));
    }
}
