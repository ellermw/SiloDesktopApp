using SiloPlayer.Core.Api;
using SiloPlayer.Core.Services.Admin;

namespace SiloPlayer.Tests;

/// <summary>The channels of a source: pages, filters, choices, switches and collections (WebUI <c>liveChannels.test.tsx</c>, <c>liveReview.test.tsx</c>).</summary>
public sealed class AdminTvSourceChannelsControllerTests
{
    private static readonly Task<HttpResponseMessage?> ServerAnswers = Task.FromResult<HttpResponseMessage?>(null);

    private static void Run(Func<AdminTvSourceChannelsBench, Task> test, AdminTvSourceChannelsServer? server = null) => AdminTvSourceChannelsBench.Run(test, server);
    private static Task UntilAsync(Func<bool> condition, string what) => AdminTvPage.UntilAsync(condition, what);
    private static Task<HttpResponseMessage?> Answer(HttpResponseMessage response) => Task.FromResult<HttpResponseMessage?>(response);

    // --- Pages and filters ----------------------------------------------------------------

    [Fact]
    public void ReadsOnlyThePageShownAndPagesOnTheServer() => Run(async bench =>
    {
        Assert.True(bench.Controller.IsOpening);
        bench.Show();
        Assert.True(bench.Controller is { IsOpening: true, IsPlaceholder: true, CountText: null });
        await bench.SettleAsync();
        Assert.Equal("limit=50", bench.LastRead);
        Assert.Single(bench.Server.Reads);
        Assert.Equal((50, 631L, 13L, 1), (bench.Controller.Rows.Count, bench.Controller.Total, bench.Controller.PageCount, bench.Controller.PageNumber));
        Assert.Equal("Showing 1-50 of 631", bench.Controller.CountText);
        Assert.Equal(["News", "Sports"], bench.Controller.Groups.Names);
        bench.Controller.NextPage();
        // The page before stays until the next one is in, and nothing is done to it.
        Assert.Equal("ch-1", bench.Controller.Rows[0].ChannelId);
        Assert.True(bench.Controller is { IsPlaceholder: true, CanGoNext: false, CanChoose: false });
        await bench.SettleAsync();
        Assert.Equal("limit=50&cursor=50", bench.LastRead);
        Assert.Equal(("ch-51", 50L, "Showing 51-100 of 631"), (bench.Controller.Rows[0].ChannelId, bench.Controller.RowsBefore, bench.Controller.CountText));
        // Back within a quarter of a minute it is not read again.
        bench.Controller.PreviousPage();
        Assert.Equal("ch-1", bench.Controller.Rows[0].ChannelId);
        Assert.Equal(2, bench.Server.Reads.Count);
        bench.Time.Advance(TimeSpan.FromSeconds(16));
        bench.Controller.NextPage();
        Assert.Equal("ch-51", bench.Controller.Rows[0].ChannelId);
        await UntilAsync(() => bench.Server.Reads.Count == 4, "the page and the count to be read again");
    }, AdminTvSourceChannelsServer.Many());

    [Fact]
    public void GoesBackToTheFirstPageWhenALaterOneHasEmptied() => Run(async bench =>
    {
        bench.Server.PageRows = 2;
        await bench.OpenAsync();
        Assert.Null(bench.Controller.PageCount);
        Assert.Equal("Showing 1-2 of 3", bench.Controller.CountText);
        await bench.ReadAsync(bench.Controller.NextPage);
        Assert.Equal("ch-3", bench.Controller.Rows.Single().ChannelId);
        Assert.Equal("Showing 3-3 of 3", bench.Controller.CountText);
        Assert.Equal(2L, bench.Controller.PageCount);
        bench.Server.List.RemoveAll(row => row.Id == "ch-3");
        bench.Server.LastRefresh = "2026-12-20T11:00:00.000Z";
        bench.Show();
        await UntilAsync(() => bench.Controller is { PageNumber: 1, Settled: true, Rows.Count: 2 }, "the first page");
        Assert.False(bench.Controller.HasPager);
    });

    [Fact]
    public void AFailedCountCanBeRetriedWithoutLosingTheDisplayedPage() => Run(async bench =>
    {
        bench.Server.PageRows = 2;
        await bench.OpenAsync();
        bench.Time.Advance(TimeSpan.FromMinutes(6));
        bench.Kit.Http.Respond = (request, ct) => request.RequestUri!.Query == "?limit=50"
            ? Task.FromResult(AdminTvServer.Problem(503, "unavailable", "")) : bench.Server.RespondAsync(request, ct);
        bench.Controller.NextPage();
        await UntilAsync(() => bench.Controller is { CountFailed: true, IsPlaceholder: false, Rows.Count: 1 }, "the cursor page without its count");
        Assert.Null(bench.Controller.Total);
        bench.Controller.ChoosePage(true);
        Assert.True(bench.Controller.OffersActions);
        Assert.False(bench.Controller.OffersWhole);
        bench.Kit.Http.Respond = bench.Server.RespondAsync;
        bench.Controller.Retry();
        await UntilAsync(() => bench.Controller.Total == 3, "the count");
        Assert.False(bench.Controller.CountFailed);
        Assert.Equal(["ch-3"], bench.Controller.Choice.Ids);
        Assert.Equal("limit=50", bench.LastRead);
    });

    [Fact]
    public void CountsAndGuidePublicationInvalidateRowsWithoutASourceRefresh() => Run(async bench =>
    {
        bench.Server.Guides.Add(AdminTvSourceChannelsServer.Guide());
        await bench.OpenAsync();
        var row = bench.Server.Row("ch-1");
        row.Enabled = true;
        bench.Show();
        await UntilAsync(() => bench.Shown("ch-1").Enabled, "an external enable");
        row.Match = "override";
        bench.Show();
        await UntilAsync(() => bench.Shown("ch-1").HasGuide, "an external mapping");
        row.Key = "changed";
        bench.Server.Guides[0]["last_success_at"] = "2026-12-20T12:00:00Z";
        bench.Show();
        await UntilAsync(() => bench.Shown("ch-1").Guide.ChannelKey == "changed", "a guide publication");
        row.Version++;
        bench.Controller.LineupChanged();
        await UntilAsync(() => bench.Shown("ch-1").Etag == row.Etag, "a change without a count change");
    });

    [Fact]
    public void SearchesOnceTypingRestsAndKeepsWhatIsPicked() => Run(async bench =>
    {
        await bench.OpenAsync();
        bench.Controller.ChooseRow(bench.Shown("ch-2"), true, false);
        bench.Controller.SetTyped("channel 1");
        Assert.True(bench.Controller is { SearchSent: false, CanChoose: false, Settled: false, OffersActions: false, Total: null });
        bench.Time.Advance(TimeSpan.FromMilliseconds(200));
        bench.Controller.SetTyped("channel 63 ");
        bench.Time.Advance(TimeSpan.FromMilliseconds(200));
        await AdminTvPage.RestAsync();
        Assert.Single(bench.Server.Reads);
        await bench.ReadAsync(() => bench.Time.Advance(TimeSpan.FromMilliseconds(100)));
        Assert.Equal("limit=50&q=channel 63", bench.LastRead);
        Assert.Equal((3L, 1L, 0, 1), (bench.Controller.Total, bench.Controller.ChosenCount, bench.Controller.ChosenOnPage, bench.Controller.ChosenElsewhere));
        Assert.Equal("1 selected", bench.Controller.CountText);
        bench.Controller.SetTyped(new string('x', 250));
        Assert.Equal(200, bench.Controller.Typed.Length);
    }, AdminTvSourceChannelsServer.Many());

    [Fact]
    public void AsksForAStateAndAGroupAndSaysWhatAWholeChoiceCovers() => Run(async bench =>
    {
        await bench.OpenAsync();
        Assert.True(bench.Controller.OffersGroups);
        await bench.ReadAsync(() => bench.Controller.SetState(AdminTvSourceChannelState.NoGuide));
        await bench.ReadAsync(() => bench.Controller.SetGroup("News"));
        Assert.Equal("limit=50&group=News&matched=false", bench.LastRead);
        Assert.True(bench.Controller.OffersWhole);
        bench.Controller.ChooseWhole();
        Assert.Equal((316L, 50, "316 selected"), (bench.Controller.ChosenCount, bench.Controller.ChosenOnPage, bench.Controller.CountText));
        Assert.Equal(["News", "Without guide"], bench.Controller.WholeParts);
        Assert.False(bench.Controller.OffersCollect);
        // It belongs to its filter: another one drops it, and coming back does not bring it back.
        bench.Controller.SetState(AdminTvSourceChannelState.All);
        Assert.False(bench.Controller.Choice.IsWhole);
        bench.Controller.SetState(AdminTvSourceChannelState.NoGuide);
        await bench.SettleAsync();
        Assert.Equal(0, bench.Controller.ChosenCount);
        bench.Controller.ChooseWhole();
        bench.Controller.SetTyped("x");
        Assert.False(bench.Controller.Choice.IsWhole);
    }, AdminTvSourceChannelsServer.Many());

    [Fact]
    public void ShowsEveryChannelAgainWhenItsGroupIsGone() => Run(async bench =>
    {
        await bench.OpenAsync();
        await bench.ReadAsync(() => bench.Controller.SetGroup("News"));
        // A refresh put every channel in no group.
        foreach (var row in bench.Server.List) row.Group = null;
        await bench.Controller.SetOnAsync(bench.Shown("ch-1"), true);
        await UntilAsync(() => bench.Controller is { Group: null, Settled: true, Rows.Count: 2 }, "every channel");
        Assert.False(bench.Controller.OffersGroups);
        Assert.DoesNotContain(bench.Server.Writes, write => write.Op.EndsWith("/lookup"));
    }, AdminTvSourceChannelsServer.With(2, (row, index) => row.Group = index == 1 ? "News" : "Sports"));

    [Fact]
    public void AGroupOnAnotherPageOfTheGroupsIsLookedUpByItsName() => Run(async bench =>
    {
        bench.Server.GroupRows = 1;
        await bench.OpenAsync();
        await bench.Controller.Groups.NextAsync();
        await bench.ReadAsync(() => bench.Controller.SetGroup("Sports"));
        Assert.Empty(bench.Server.WritesOf("/lookup"));
        await bench.Controller.Groups.PreviousAsync();
        await UntilAsync(() => bench.Server.WritesOf("/lookup").Count() == 1, "the question about the group");
        AdminTvSourceChannelsBench.Same("""{"groups":["Sports"]}""", bench.Server.WritesOf("/lookup").Single().Body);
        Assert.Equal("Sports", bench.Controller.Group);
        // It cannot be asked: that is said, and tried again on request.
        bench.Server.Intercept = (op, _) => op.EndsWith("/lookup") ? Answer(AdminTvServer.Problem(503, "unavailable", "")) : ServerAnswers;
        bench.Server.LastRefresh = "2026-12-20T11:00:00.000Z";
        bench.Show();
        await UntilAsync(() => bench.Controller.GroupsFailed, "the failure");
        Assert.Equal("Sports", bench.Controller.Group);
        bench.Server.List.RemoveAll(row => row.Group == "Sports");
        bench.Server.Intercept = (_, _) => ServerAnswers;
        await bench.Controller.RetryGroupsAsync();
        await UntilAsync(() => bench.Controller.Group == null, "every group");
        Assert.False(bench.Controller.GroupsFailed);
    }, AdminTvSourceChannelsServer.With(3, (row, index) => row.Group = index == 1 ? "News" : "Sports"));

    [Fact]
    public void AListThatFailsIsReadAgainOnRequestAndDropsAWholeChoice() => Run(async bench =>
    {
        await bench.OpenAsync();
        bench.Controller.ChooseWhole();
        bench.Server.Intercept = (op, _) => op.EndsWith("/s1/channels") ? Answer(AdminTvServer.Problem(503, "unavailable", "")) : ServerAnswers;
        bench.Server.LastRefresh = "2026-12-20T11:00:00.000Z";
        bench.Show();
        await UntilAsync(() => bench.Controller.Failed, "the failure");
        Assert.True(bench.Controller is { Page: null, Choice.IsWhole: false, Settled: true, IsPlaceholder: false });
        await AdminTvPage.RestAsync();
        Assert.Equal(2, bench.Server.Reads.Count);
        bench.Server.Intercept = (_, _) => ServerAnswers;
        bench.Controller.Retry();
        await UntilAsync(() => bench.Controller.Rows.Count == 50, "the list");
        Assert.False(bench.Controller.Failed);
    }, AdminTvSourceChannelsServer.Many());

    [Fact]
    public void ASourceWithoutChannelsReadsNothingUntilItHasSome() => Run(async bench =>
    {
        bench.Show();
        await AdminTvPage.RestAsync();
        Assert.True(bench.Controller is { IsEmpty: true, IsOpening: false });
        Assert.Empty(bench.Server.Asked);
        bench.Server.Add(1);
        bench.Show();
        await bench.SettleAsync();
        Assert.Single(bench.Controller.Rows);
        // The same records again are no news.
        var (source, guides) = (bench.Server.Source(), bench.Server.Guides.ToArray());
        bench.Controller.Show(source, guides);
        var changes = 0;
        bench.Controller.Changed += () => changes++;
        bench.Controller.Show(source, guides);
        Assert.Equal((0, 1), (changes, bench.Server.Reads.Count));
    }, new());

    // --- Enable and disable -----------------------------------------------------------------

    [Fact]
    public void TurnsAWholeSourceOnInOneSwitch() => Run(async bench =>
    {
        await bench.OpenAsync();
        bench.Controller.ChooseWhole();
        await bench.Controller.EnableAsync();
        AdminTvSourceChannelsBench.Same("""{"enabled":true,"all":true,"expected_matched":631}""", bench.Server.Writes.Single().Body);
        Assert.Equal(0, bench.Controller.ChosenCount);
        // The rows show it at once.
        Assert.All(bench.Controller.Rows, row => Assert.True(row.Enabled));
        Assert.Equal(631, bench.Controller.Source.EnabledCount);
        Assert.Equal(["Success: Enabled 631 channels"], bench.Said);
        Assert.Equal(1, bench.SourceAsked);
    }, AdminTvSourceChannelsServer.Many());

    [Fact]
    public void TurnsPickedChannelsOnByIdAndOneByItsSwitch() => Run(async bench =>
    {
        bench.Server.Sharing = 2;
        await bench.OpenAsync();
        bench.Controller.ChooseRow(bench.Shown("ch-1"), true, false);
        bench.Controller.ChooseRow(bench.Shown("ch-3"), true, false);
        await bench.Controller.EnableAsync();
        AdminTvSourceChannelsBench.Same("""{"enabled":true,"channel_ids":["ch-1","ch-3"]}""", bench.Server.Writes.Last().Body);
        await UntilAsync(() => bench.Toasts.Count == 2, "the warning");
        Assert.Equal("Success: Enabled 2 channels", bench.Said[0]);
        Assert.StartsWith("Warning: 2 channels now share a number", bench.Said[1]);
        Assert.True(bench.Toasts[1] is { ShowsShared: true, ActionLabel: "Show them", DurationMs: 15_000 });
        Assert.EndsWith("/channels?limit=1&source_id=s1&shares_number=true&ids=ch-1&ids=ch-3", bench.Kit.Http.Requests.Last(request => request.Contains("shares_number")));
        await bench.SettleAsync();
        bench.Toasts.Clear();
        bench.Server.Sharing = 0;
        var switching = bench.Controller.SetOnAsync(bench.Shown("ch-2"), true);
        // The switch stays where it was put while that is being done, and nothing else can be switched.
        Assert.True(bench.Controller.IsOn(bench.Shown("ch-2")));
        Assert.True(bench.Controller.Working);
        await bench.Controller.SetOnAsync(bench.Shown("ch-1"), false);
        await switching;
        AdminTvSourceChannelsBench.Same("""{"enabled":true,"channel_ids":["ch-2"]}""", bench.Server.Writes.Last().Body);
        Assert.Equal(2, bench.Server.WritesOf("/switch").Count());
        Assert.Empty(bench.Toasts);
    });

    [Fact]
    public void MoreIdsThanOneSwitchNamesAreSentInParts() => Run(async bench =>
    {
        await bench.OpenAsync();
        bench.Controller.Choice.ChooseOnly(Enumerable.Range(1, AdminTvSourceChannelsApi.SwitchLimit + 5).Select(index => "ch-" + index));
        await bench.Controller.EnableAsync();
        Assert.Equal([10_000, 5], bench.Server.WritesOf("/switch").Select(write => write.Body!["channel_ids"]!.AsArray().Count));
        Assert.Equal("Success: Enabled 3 channels", bench.Said[0]);
        // So many are asked about as their source.
        await UntilAsync(() => bench.Kit.Http.Requests.Any(request => request.EndsWith("limit=1&source_id=s1&shares_number=true")), "the shared numbers");
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OnlyUnconfirmedBatchesRemainSelectedAfterAnInterruption(bool timeout) => Run(async bench =>
    {
        bench.Server.Guides.Add(AdminTvSourceChannelsServer.Guide());
        await bench.OpenAsync();
        bench.Controller.Choice.ChooseOnly(Enumerable.Range(1, 10_001).Select(index => "ch-" + index));
        bench.Server.Intercept = (op, body) => op.EndsWith("/switch") && body!["channel_ids"]!.AsArray().Count == 1
            ? timeout ? Task.FromException<HttpResponseMessage?>(new TimeoutException()) : Answer(AdminTvServer.Problem(422, "validation_failed", "Refused."))
            : ServerAnswers;
        await bench.Controller.EnableAsync();
        Assert.Equal(["ch-10001"], bench.Controller.Choice.Ids);
        Assert.All(bench.Controller.Rows, row => Assert.True(row.Enabled));
        Assert.Contains("Enabled 3 channels", bench.Said.Single());
        Assert.Contains("10,000 of 10,001", bench.Said.Single());
        Assert.Contains(timeout ? "may have been applied" : "refused", bench.Said.Single());
        Assert.Equal(AdminTvGuideAdviceKind.Behind, bench.Controller.Advice!.Kind);
        await UntilAsync(() => bench.Kit.Http.Requests.Any(request => request.Contains("shares_number=true")), "the shared numbers check");
    });

    [Fact]
    public void AsksBeforeAWholeGroupIsTurnedOffWithWhoIsWatchingAChannelOfIt() => Run(async bench =>
    {
        bench.Server.Watched.AddRange(["ch-1", "ch-2"]);
        await bench.OpenAsync();
        await bench.ReadAsync(() => bench.Controller.SetGroup("Sports"));
        bench.Controller.ChooseWhole();
        await bench.Controller.DisableAsync();
        Assert.Equal("Disable 315 channels?", bench.Controller.AskingOffTitle);
        Assert.Contains("Checking active viewers", bench.Controller.AskingOffDescription);
        Assert.True(bench.Controller.IsOffDestructive);
        await UntilAsync(() => bench.Controller.WatchingState == AdminTvWatchingState.Known, "who is watching");
        Assert.Equal("Hides these channels from Live. 1 active viewer will be disconnected. Re-enabling the full list later will also enable channels that are already disabled.",
            bench.Controller.AskingOffDescription);
        Assert.Contains(bench.Server.Reads, read => read.GetValueOrDefault("channel_id") == "ch-1" && read["group"] == "Sports");
        Assert.Empty(bench.Server.Writes);
        // It is asked again twice a minute while the question stands.
        bench.Server.Watched.Clear();
        bench.Time.Advance(TimeSpan.FromSeconds(30));
        await UntilAsync(() => !bench.Controller.IsOffDestructive, "nobody to watch");
        await bench.Controller.ConfirmOffAsync();
        AdminTvSourceChannelsBench.Same("""{"enabled":false,"filter":{"group":"Sports"},"expected_matched":315}""", bench.Server.Writes.Single().Body);
        Assert.Null(bench.Controller.AskingOff);
    }, AdminTvSourceChannelsServer.Many(enabled: true));

    [Fact]
    public void SwitchesNoMoreThanTheQuestionSaidAndAsksAgainWithTheNewCount() => Run(async bench =>
    {
        await bench.OpenAsync();
        bench.Controller.ChooseWhole();
        for (var index = 700; index < 780; index++) bench.Server.Add(index, (row, _) => row.Enabled = true);
        await bench.Controller.DisableAsync();
        Assert.Equal(631, bench.Controller.AskingOffCount);
        await UntilAsync(() => !bench.Controller.IsOffDestructive, "no viewers before the recount");
        bench.Server.Watched.Add("ch-700");
        await bench.Controller.ConfirmOffAsync();
        Assert.Equal(711, bench.Controller.AskingOffCount);
        Assert.True(bench.Controller.IsOffDestructive);
        await UntilAsync(() => bench.Controller.Watching == 1, "the viewer of a newly included channel");
        Assert.Equal("The channel list changed, so nothing was updated. Review the new count and try again.", bench.Controller.AskingOff!.Error);
        Assert.All(bench.Server.List, row => Assert.True(row.Enabled));
        Assert.True(bench.Controller.Choice.IsWhole);
        Assert.Empty(bench.Toasts);
        await UntilAsync(() => bench.Controller.CanConfirmOff, "the count to be known");
        await bench.Controller.ConfirmOffAsync();
        Assert.Equal(711, bench.Server.Writes.Last().Body!["expected_matched"]!.GetValue<int>());
        Assert.All(bench.Server.List, row => Assert.False(row.Enabled));
        Assert.Equal(["Success: Disabled 711 channels"], bench.Said);
    }, AdminTvSourceChannelsServer.Many(enabled: true));

    [Fact]
    public void SaysWhenNothingIsLeftToTurnOffAndAsksNothingByItselfAfterwards() => Run(async bench =>
    {
        await bench.OpenAsync();
        await bench.ReadAsync(() => bench.Controller.SetState(AdminTvSourceChannelState.On));
        bench.Controller.ChooseWhole();
        await bench.Controller.DisableAsync();
        foreach (var row in bench.Server.List) row.Enabled = false;
        await bench.Controller.ConfirmOffAsync();
        Assert.Equal(["Success: No channels remaining to update."], bench.Said);
        Assert.Null(bench.Controller.AskingOff);
        await bench.SettleAsync();
        bench.Controller.SetState(AdminTvSourceChannelState.All);
        await bench.SettleAsync();
        bench.Controller.ChooseWhole();
        Assert.Equal(631, bench.Controller.ChosenCount);
        Assert.Null(bench.Controller.AskingOff);
    }, AdminTvSourceChannelsServer.Many(enabled: true));

    [Fact]
    public void AnotherSwitchThatRunsIsSaidAndTheChoiceStays() => Run(async bench =>
    {
        await bench.OpenAsync();
        bench.Controller.ChooseWhole();
        bench.Server.Intercept = (op, _) => op.EndsWith("/switch") ? Answer(AdminTvServer.Problem(409, "conflict", "", "switch_running")) : ServerAnswers;
        await bench.Controller.EnableAsync();
        Assert.Equal(["Error: Another bulk update is already in progress. Try again shortly."], bench.Said);
        Assert.Equal(631, bench.Controller.ChosenCount);
        // Any other failure lets go of the whole: what became of it is not known.
        bench.Server.Intercept = (op, _) => op.EndsWith("/switch") ? Answer(AdminTvServer.Problem(503, "unavailable", "Try again.")) : ServerAnswers;
        await bench.SettleAsync();
        await bench.Controller.EnableAsync();
        Assert.Equal("Error: Try again.", bench.Said[^1]);
        Assert.False(bench.Controller.Choice.IsWhole);
    }, AdminTvSourceChannelsServer.Many());

    [Fact]
    public void AsksBeforeAllOfAShortSourceAndBeforeOneChannelSomeoneWatches() => Run(async bench =>
    {
        bench.Server.Watched.Add("ch-2");
        await bench.OpenAsync();
        bench.Controller.ChoosePage(true);
        await bench.Controller.DisableAsync();
        Assert.Equal(("Disable 3 channels?", 3), (bench.Controller.AskingOffTitle, bench.Controller.AskingOff!.Ids!.Count));
        bench.Controller.CloseOff();
        bench.Controller.ClearChosen();

        var turning = bench.Controller.SetOnAsync(bench.Shown("ch-2"), false);
        Assert.False(bench.Controller.IsOn(bench.Shown("ch-2")));
        await turning;
        Assert.Equal(["ch-2"], bench.Controller.AskingOff!.Ids);
        // Nothing is switched yet: the row's switch is back.
        Assert.True(bench.Controller.IsOn(bench.Shown("ch-2")));
        Assert.Equal("Hides this channel from Live. 1 active viewer will be disconnected.", bench.Controller.AskingOffDescription);
        bench.Controller.CloseOff();
        var before = bench.Shown("ch-1");
        await bench.Controller.SetOnAsync(before, false);
        Assert.Null(bench.Controller.AskingOff);
        AdminTvSourceChannelsBench.Same("""{"enabled":false,"channel_ids":["ch-1"]}""", bench.Server.Writes.Single().Body);
        Assert.Empty(bench.Toasts);
        // A row that has not been drawn since is pressed again: it goes by what the channel is now.
        await bench.Controller.SetOnAsync(before, true);
        AdminTvSourceChannelsBench.Same("""{"enabled":true,"channel_ids":["ch-1"]}""", bench.Server.Writes.Last().Body);
    }, AdminTvSourceChannelsServer.With(3, (row, _) => row.Enabled = true));

    [Fact]
    public void AServerSlowToSayWhoIsWatchingIsNotWaitedFor() => Run(async bench =>
    {
        await bench.OpenAsync();
        var answer = new TaskCompletionSource();
        bench.Server.Intercept = async (op, _) => { if (op.EndsWith("/streams")) await answer.Task; return null; };
        var turning = bench.Controller.SetOnAsync(bench.Shown("ch-1"), false);
        await UntilAsync(() => bench.Server.Asked.Contains("GET /api/v2/admin/tv/streams"), "the question to the server");
        Assert.True(bench.Controller.Working);
        bench.Time.Advance(TimeSpan.FromSeconds(2));
        await turning;
        Assert.Equal(AdminTvWatchingState.Checking, bench.Controller.WatchingState);
        answer.SetResult();
        await UntilAsync(() => bench.Controller.WatchingState == AdminTvWatchingState.Known, "who is watching");
        Assert.False(bench.Controller.IsOffDestructive);
        // When it cannot be read at all, the question says so.
        bench.Controller.CloseOff();
        bench.Server.Intercept = (op, _) => op.EndsWith("/streams") ? Answer(AdminTvServer.Problem(503, "unavailable", "")) : ServerAnswers;
        await bench.Controller.SetOnAsync(bench.Shown("ch-1"), false);
        await UntilAsync(() => bench.Controller.WatchingState == AdminTvWatchingState.Unknown, "that it cannot be read");
        Assert.True(bench.Controller.IsOffDestructive);
        Assert.Empty(bench.Server.Writes);
    }, AdminTvSourceChannelsServer.With(3, (row, _) => row.Enabled = true));

    [Fact]
    public void WhileLiveChannelsAreOffNobodyIsWatchingAndNobodyIsAsked() => Run(async bench =>
    {
        bench.Server.LiveEnabled = false;
        bench.Server.Watched.Add("ch-1");
        await bench.OpenAsync();
        await UntilAsync(() => bench.Server.Asked.Contains("GET /api/v2/admin/tv/settings"), "the settings");
        await AdminTvPage.RestAsync();
        await bench.Controller.SetOnAsync(bench.Shown("ch-1"), false);
        Assert.Null(bench.Controller.AskingOff);
        Assert.Single(bench.Server.Writes);
        Assert.DoesNotContain("GET /api/v2/admin/tv/streams", bench.Server.Asked);
    }, AdminTvSourceChannelsServer.With(3, (row, _) => row.Enabled = true));

    [Fact]
    public void AFailedRefreshOfDisabledSettingsStillChecksViewers() => Run(async bench =>
    {
        bench.Server.LiveEnabled = false;
        await bench.OpenAsync();
        await AdminTvPage.RestAsync();
        bench.Time.Advance(TimeSpan.FromSeconds(61));
        bench.Server.LiveEnabled = true;
        bench.Server.Watched.Add("ch-1");
        bench.Server.Intercept = (op, _) => op.EndsWith("/settings") ? Answer(AdminTvServer.Problem(503, "unavailable", "")) : ServerAnswers;
        await bench.Controller.SetOnAsync(bench.Shown("ch-1"), false);
        Assert.Equal(1, bench.Controller.Watching);
        Assert.NotNull(bench.Controller.AskingOff);
        Assert.Empty(bench.Server.Writes);
    }, AdminTvSourceChannelsServer.With(3, (row, _) => row.Enabled = true));

    [Fact]
    public void WhatIsChosenWhileASwitchRunsStaysChosen() => Run(async bench =>
    {
        await bench.OpenAsync();
        var answer = new TaskCompletionSource();
        bench.Server.Intercept = async (op, _) => { if (op.EndsWith("/switch")) await answer.Task; return null; };
        bench.Controller.ChooseRow(bench.Shown("ch-1"), true, false);
        var switching = bench.Controller.EnableAsync();
        bench.Controller.ChooseRow(bench.Shown("ch-2"), true, false);
        answer.SetResult();
        await switching;
        Assert.Equal(["ch-2"], bench.Controller.Choice.Ids);

        // And so does a whole choice made of another group.
        answer = new();
        await bench.SettleAsync();
        await bench.ReadAsync(() => bench.Controller.SetGroup("Sports"));
        bench.Controller.ChooseWhole();
        switching = bench.Controller.EnableAsync();
        bench.Controller.ClearChosen();
        bench.Controller.SetGroup("News");
        await UntilAsync(() => bench.Controller.OffersWhole, "the other group");
        bench.Controller.ChooseWhole();
        answer.SetResult();
        await switching;
        Assert.Equal(316, bench.Controller.ChosenCount);
        AdminTvSourceChannelsBench.Same("""{"enabled":true,"filter":{"group":"Sports"},"expected_matched":315}""", bench.Server.Writes.Last().Body);
    }, AdminTvSourceChannelsServer.Many());

    [Fact]
    public void AFailedSwitchKeepsWhatWasPickedAndReadsTheListAgain() => Run(async bench =>
    {
        await bench.OpenAsync();
        bench.Server.Intercept = (op, _) => op.EndsWith("/switch") ? Answer(AdminTvServer.Problem(503, "unavailable", "Try again.")) : ServerAnswers;
        bench.Controller.ChooseRow(bench.Shown("ch-1"), true, false);
        await bench.ReadAsync(() => _ = bench.Controller.EnableAsync());
        Assert.Equal(["Error: Try again."], bench.Said);
        Assert.Equal(["ch-1"], bench.Controller.Choice.Ids);
        Assert.False(bench.Shown("ch-1").Enabled);
        // A row's switch goes back to what is so.
        await bench.Controller.SetOnAsync(bench.Shown("ch-2"), true);
        Assert.False(bench.Controller.IsOn(bench.Shown("ch-2")));
    });

    [Fact]
    public void OneChannelLeftOfAWholeChoiceIsTurnedOffUnderTheCountGuard() => Run(async bench =>
    {
        bench.Server.PageRows = 1;
        await bench.OpenAsync();
        bench.Controller.ChooseWhole();
        bench.Server.List.RemoveAll(row => row.Id != "ch-1");
        bench.Server.LastRefresh = "2026-12-20T11:00:00.000Z";
        await bench.ReadAsync(bench.Show);
        await UntilAsync(() => bench.Controller.ChosenCount == 1, "one channel");
        await bench.Controller.DisableAsync();
        Assert.Empty(bench.Server.Writes);
        await bench.Controller.ConfirmOffAsync();
        AdminTvSourceChannelsBench.Same("""{"enabled":false,"all":true,"expected_matched":1}""", bench.Server.Writes.Single().Body);
        Assert.False(bench.Server.Row("ch-1").Enabled);
        Assert.Equal(["Success: Disabled 1 channel"], bench.Said);
    }, AdminTvSourceChannelsServer.With(3, (row, _) => row.Enabled = true));

    [Fact]
    public void AWholeChoiceShrinkingToOneNeverDisablesTheCachedLaterPage() => Run(async bench =>
    {
        bench.Server.PageRows = 2;
        await bench.OpenAsync();
        await bench.ReadAsync(() => bench.Controller.SetGroup("News"));
        await bench.ReadAsync(bench.Controller.NextPage);
        bench.Controller.ChooseWhole();
        foreach (var row in bench.Server.List.Skip(1)) row.Group = "Sports";
        var later = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bench.Kit.Http.Respond = async (request, ct) =>
        {
            if (request.RequestUri!.Query.Contains("cursor=")) await later.Task.WaitAsync(ct);
            return await bench.Server.RespondAsync(request, ct);
        };
        try
        {
            bench.Server.LastRefresh = "2026-12-20T11:00:00Z";
            bench.Show();
            await UntilAsync(() => bench.Controller.ChosenCount == 1, "one match with page two pending");
            Assert.Equal("ch-3", bench.Controller.Rows[0].ChannelId);
            await bench.Controller.DisableAsync();
            Assert.Empty(bench.Server.Writes);
            bench.Server.Row("ch-2").Group = "News";
            await bench.Controller.ConfirmOffAsync();
            AdminTvSourceChannelsBench.Same("""{"enabled":false,"filter":{"group":"News"},"expected_matched":1}""", bench.Server.Writes.Single().Body);
            Assert.All(bench.Server.List, row => Assert.True(row.Enabled));
            Assert.Equal(2, bench.Controller.AskingOffCount);
        }
        finally { later.TrySetResult(); }
    }, AdminTvSourceChannelsServer.With(4, (row, _) => { row.Group = "News"; row.Enabled = true; }));

    [Fact]
    public void AnOlderGuideRefreshCannotClearANewerChange() => Run(async bench =>
    {
        bench.Server.Guides.Add(AdminTvSourceChannelsServer.Guide());
        bench.Server.Guides.Add(AdminTvSourceChannelsServer.Guide("g2"));
        await bench.OpenAsync();
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bench.Server.Intercept = async (op, _) => { if (op.EndsWith("/g2/refresh")) await finish.Task; return null; };
        var refreshing = bench.Controller.RefreshGuidesAsync();
        await UntilAsync(() => bench.Server.WritesOf("/refresh").Count() == 2, "both refreshes");
        await bench.Controller.SetOnAsync(bench.Shown("ch-1"), true);
        finish.SetResult();
        await refreshing;
        Assert.Equal(AdminTvGuideAdviceKind.Behind, bench.Controller.Advice!.Kind);
    });

    // --- The line about guides ------------------------------------------------------------------

    [Fact]
    public void OffersAGuideRefreshWhileOneCanHelpAndNotAfterIt() => Run(async bench =>
    {
        bench.Server.Guides.Add(AdminTvSourceChannelsServer.Guide(status: "never_refreshed"));
        bench.Server.Guides.Add(AdminTvSourceChannelsServer.Guide("g2", enabled: false));
        var state = "queued";
        bench.Server.Intercept = (op, _) =>
        {
            if (op.EndsWith("/g1/refresh")) return Answer(AdminTvServer.Json(new() { ["id"] = "j", ["state"] = "queued" }, 202));
            if (!op.EndsWith("/jobs/j")) return ServerAnswers;
            if (state == "succeeded") { bench.Server.Row("ch-1").Match = "guide_id"; bench.Server.Guides[0] = AdminTvSourceChannelsServer.Guide(); }
            return Answer(AdminTvServer.Json(new() { ["id"] = "j", ["state"] = state }));
        };
        await bench.OpenAsync();
        Assert.StartsWith("3 channels have no guide data yet.", bench.Controller.AdviceText);
        Assert.Equal(AdminTvGuideAdviceKind.Behind, bench.Controller.Advice!.Kind);
        var refreshing = bench.Controller.RefreshGuidesAsync();
        Assert.True(bench.Controller.IsRefreshingGuides);
        await bench.Controller.RefreshGuidesAsync();
        await UntilAsync(() => bench.Server.WritesOf("/refresh").Any(), "the refresh");
        await AdminTvPage.RestAsync();
        bench.Time.Advance(TimeSpan.FromMilliseconds(1500));
        await UntilAsync(() => bench.Server.Asked.Contains("GET /api/v2/admin/tv/jobs/j"), "the job to be read");
        await AdminTvPage.RestAsync();
        state = "succeeded";
        bench.Time.Advance(TimeSpan.FromMilliseconds(1500));
        await refreshing;
        Assert.Equal(["Success: Guide refreshed"], bench.Said);
        Assert.Single(bench.Server.WritesOf("/refresh"));
        // What is still unmatched does not wait for a refresh any more.
        Assert.Equal("2 channels aren’t in your guide. Map the ones you need or disable the rest.", bench.Controller.AdviceText);
        await UntilAsync(() => bench.Shown("ch-1").HasGuide, "the list");
        // A channel turned on does again.
        await bench.Controller.SetOnAsync(bench.Shown("ch-2"), true);
        Assert.Equal(AdminTvGuideAdviceKind.Behind, bench.Controller.Advice!.Kind);
    });

    [Fact]
    public void AHeldOrFailedGuideRefreshIsNotCalledRefreshed() => Run(async bench =>
    {
        bench.Server.Guides.Add(AdminTvSourceChannelsServer.Guide());
        bench.Server.Guides.Add(AdminTvSourceChannelsServer.Guide("g2"));
        bench.Server.Intercept = (op, _) => op.EndsWith("/g1/refresh") ? Answer(AdminTvServer.Json(new()
        {
            ["id"] = "j", ["state"] = "succeeded", ["held"] = new System.Text.Json.Nodes.JsonObject { ["code"] = "shrank", ["from"] = 200, ["to"] = 3, ["from_programs"] = 9000, ["to_programs"] = 12 },
        }, 202)) : ServerAnswers;
        await bench.OpenAsync();
        bench.Controller.ChannelsAdded();
        Assert.Equal(AdminTvGuideAdviceKind.Behind, bench.Controller.Advice!.Kind);
        await bench.Controller.RefreshGuidesAsync();
        Assert.Contains("3 of 200 channels", bench.Said.Single());
        Assert.Equal(AdminTvToastKind.Warning, bench.Toasts.Single().Kind);
        Assert.Equal(AdminTvGuideAdviceKind.Behind, bench.Controller.Advice!.Kind);
        bench.Toasts.Clear();
        bench.Server.Intercept = (op, _) => op.EndsWith("/g1/refresh") ? Answer(AdminTvServer.Problem(503, "unavailable", "")) : ServerAnswers;
        await bench.Controller.RefreshGuidesAsync();
        Assert.Equal(["Error: Guide refresh didn’t finish. Check the guide source for details."], bench.Said);
    });

    [Fact]
    public void ANewSourcesGuidesAreReadOnceAsSoonAsThereIsSomethingToMatch() => Run(async bench =>
    {
        bench.Show();
        bench.Controller.MatchNow();
        await AdminTvPage.RestAsync();
        Assert.Empty(bench.Server.WritesOf("/refresh"));
        bench.Server.Guides.Add(AdminTvSourceChannelsServer.Guide());
        bench.Show();
        await UntilAsync(() => bench.Toasts.Count == 1, "the guide to be read");
        bench.Show();
        await AdminTvPage.RestAsync();
        Assert.Single(bench.Server.WritesOf("/refresh"));
    });

    [Fact]
    public void AGuideInTroubleIsNamed() => Run(async bench =>
    {
        bench.Server.Guides.Add(AdminTvSourceChannelsServer.Guide(name: "Example guide", status: "held"));
        await bench.OpenAsync();
        Assert.Equal("3 channels have no listings, and guide source Example guide needs attention. Fix the guide source first.", bench.Controller.AdviceText);
        Assert.Equal("g1", bench.Controller.Advice!.Trouble!.Id);
        Assert.True(bench.Controller.OffersUnmatched);
        await bench.ReadAsync(bench.Controller.ShowUnmatched);
        Assert.False(bench.Controller.OffersUnmatched);
    });

    // --- Collections ------------------------------------------------------------------------------

    [Fact]
    public void AnOversizedSelectionCannotCreateAnEmptyCollection() => Run(async bench =>
    {
        await bench.OpenAsync();
        bench.Controller.Choice.ChooseOnly(Enumerable.Range(1, 10_001).Select(index => "ch-" + index));
        bench.Controller.AskCollect();
        Assert.Null(bench.Controller.Collecting);
        Assert.Contains("10,000", bench.Said.Single());
        Assert.Equal(10_001, bench.Controller.ChosenCount);
        Assert.Empty(bench.Server.Writes);
    });

    [Theory]
    [InlineData("{\"id\":\"3\",\"etag\":\"valid\"}")]
    [InlineData("{\"id\":\"3\",\"etag\":\"valid\",\"channel_ids\":null}")]
    [InlineData("{\"id\":\"4\",\"etag\":\"valid\",\"channel_ids\":[]}")]
    public void UnknownCollectionMembershipCannotBeReplaced(string detail) => Run(async bench =>
    {
        bench.Server.Collections.Add(("3", "Kids"));
        await bench.OpenAsync();
        bench.Controller.ChoosePage(true);
        bench.Controller.AskCollect();
        var dialog = bench.Controller.Collecting!;
        await UntilAsync(() => dialog.Offered != null, "the list");
        dialog.Pick("3");
        bench.Server.Intercept = (op, _) => op.EndsWith("/collections/3") ? Answer(AdminMonitorKit.Json(detail)) : ServerAnswers;
        await dialog.SubmitAsync();
        Assert.NotNull(dialog.Error);
        Assert.True(dialog.CanSubmit);
        Assert.Empty(bench.Server.Writes);
    });

    [Fact]
    public void ClosingACollectionDialogCancelsItsListRead() => Run(async bench =>
    {
        await bench.OpenAsync();
        var started = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        bench.Kit.Http.Respond = async (request, ct) =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/collections"))
            {
                started.TrySetResult(ct);
                await Task.Delay(Timeout.Infinite, ct);
            }
            return await bench.Server.RespondAsync(request, ct);
        };
        bench.Controller.ChoosePage(true);
        bench.Controller.AskCollect();
        await UntilAsync(() => started.Task.IsCompleted, "the first collection read");
        var token = await started.Task;
        bench.Controller.CloseCollect();
        Assert.True(token.IsCancellationRequested);
        bench.Kit.Http.Respond = bench.Server.RespondAsync;
        bench.Server.Collections.Add(("3", "Kids"));
        bench.Controller.AskCollect();
        await UntilAsync(() => bench.Controller.Collecting?.Offered?.Single().Name == "Kids", "the new list");
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AFailedSubmitWhileCollectionsLoadStillOffersExistingCollections(bool refuseCreate) => Run(async bench =>
    {
        bench.Server.Collections.Add(("3", "Kids"));
        await bench.OpenAsync();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bench.Server.Intercept = async (op, _) =>
        {
            if (op == "GET /api/v2/admin/tv/collections") await release.Task;
            if (refuseCreate && op.StartsWith("POST")) return AdminTvServer.Problem(409, "conflict", "Too many.");
            if (op.StartsWith("PUT")) return AdminTvServer.Problem(503, "unavailable", "Try again.");
            return null;
        };
        bench.Controller.ChoosePage(true);
        bench.Controller.AskCollect();
        var dialog = bench.Controller.Collecting!;
        await UntilAsync(() => bench.Server.Asked.Contains("GET /api/v2/admin/tv/collections"), "the list request");
        dialog.ToggleNew();
        dialog.SetName("Mine");
        await dialog.SubmitAsync();
        release.SetResult();
        if (refuseCreate)
        {
            Assert.NotNull(dialog.NameError);
            dialog.ToggleNew();
        }
        else Assert.Equal("77", dialog.CollectionId);
        await UntilAsync(() => dialog.Offered?.Any(row => row.Id == "3") == true, "the existing collection");
        Assert.False(dialog.IsCreating);
        Assert.Equal(refuseCreate ? 1 : 2, dialog.Offered!.Count);
    });

    [Fact]
    public void AddsWhatIsPickedToACollectionAsItStandsNow() => Run(async bench =>
    {
        bench.Server.Collections.Add(("3", "Kids"));
        bench.Server.CollectionChannels["3"] = ["ch-9", "ch-1"];
        await bench.OpenAsync();
        bench.Controller.ChooseRow(bench.Shown("ch-1"), true, false);
        bench.Controller.ChooseRow(bench.Shown("ch-3"), true, false);
        bench.Controller.AskCollect();
        var dialog = bench.Controller.Collecting!;
        Assert.Equal(("Add 2 channels to collection", false), (dialog.Title, dialog.CanSubmit));
        await UntilAsync(() => dialog.Offered != null, "the collections");
        dialog.Pick("3");
        // Another administrator adds one between the read and the write: it is done once more.
        var moved = false;
        bench.Server.Intercept = (op, _) =>
        {
            if (moved || !op.StartsWith("PUT")) return ServerAnswers;
            moved = true;
            bench.Server.CollectionChannels["3"].Add("ch-8");
            return Answer(AdminTvServer.Problem(412, "precondition_failed", ""));
        };
        await dialog.SubmitAsync();
        Assert.Equal(["ch-9", "ch-1", "ch-8", "ch-3"], bench.Server.CollectionChannels["3"]);
        Assert.Equal("\"col-3-3\"", bench.Server.Writes.Last().IfMatch);
        Assert.Equal(["Success: 1 channel added to Kids"], bench.Said);
        Assert.Null(bench.Controller.Collecting);
        Assert.Equal(0, bench.Controller.ChosenCount);
    });

    [Fact]
    public void MakesACollectionOnlyOnceWhenAddingToItFails() => Run(async bench =>
    {
        await bench.OpenAsync();
        bench.Controller.ChoosePage(true);
        bench.Controller.AskCollect();
        var dialog = bench.Controller.Collecting!;
        var asked = 0;
        dialog.NameAsked += () => asked++;
        await UntilAsync(() => dialog.HasNoneToChoose, "that there are none");
        Assert.True(dialog is { IsCreating: true, CanSubmit: true, Everyone: true });
        await dialog.SubmitAsync();
        Assert.Equal(("Enter a name.", 1), (dialog.NameError, asked));
        dialog.SetName(" Mine ");
        dialog.SetEveryone(false);
        bench.Server.Intercept = (op, _) => op.StartsWith("PUT") ? Answer(AdminTvServer.Problem(503, "unavailable", "Try again.")) : ServerAnswers;
        await dialog.SubmitAsync();
        Assert.Equal("Try again.", dialog.Error);
        Assert.True(dialog is { IsCreating: false, CollectionId: "77", Offered.Count: 1 });
        bench.Server.Intercept = (_, _) => ServerAnswers;
        await dialog.SubmitAsync();
        AdminTvSourceChannelsBench.Same("""{"name":"Mine","default_visible":false}""", bench.Server.WritesOf("/collections").Single().Body);
        Assert.Equal(["Success: 3 channels added to Mine"], bench.Said);
    });

    [Fact]
    public void ACollectionThatWouldHoldTooManyIsNotWritten() => Run(async bench =>
    {
        bench.Server.Collections.Add(("3", "Full"));
        bench.Server.CollectionChannels["3"] = [.. Enumerable.Range(1, 9_999).Select(index => "x" + index)];
        await bench.OpenAsync();
        bench.Controller.ChoosePage(true);
        bench.Controller.AskCollect();
        var dialog = bench.Controller.Collecting!;
        await UntilAsync(() => dialog.Offered != null, "the collections");
        dialog.Pick("3");
        await dialog.SubmitAsync();
        Assert.StartsWith("Collections can hold up to 10,000 channels.", dialog.Error);
        Assert.Empty(bench.Server.Writes);
        Assert.Equal(3, bench.Controller.ChosenCount);
        bench.Controller.CloseCollect();
        Assert.Null(bench.Controller.Collecting);
    });

    [Fact]
    public void CollectionsThatCannotBeReadAreOfferedAgain() => Run(async bench =>
    {
        bench.Server.Intercept = (op, _) => op.EndsWith("/collections") ? Answer(AdminTvServer.Problem(503, "unavailable", "")) : ServerAnswers;
        await bench.OpenAsync();
        bench.Controller.ChoosePage(true);
        bench.Controller.AskCollect();
        var dialog = bench.Controller.Collecting!;
        await UntilAsync(() => dialog.ReadFailed, "the failure");
        Assert.False(dialog.IsCreating);
        bench.Server.Intercept = (_, _) => ServerAnswers;
        bench.Server.Collections.Add(("3", "Kids"));
        await dialog.ReadAsync();
        Assert.True(dialog is { ReadFailed: false, Offered.Count: 1 });
    });

    [Fact]
    public void MakesACollectionOfTheChosenGroup() => Run(async bench =>
    {
        await bench.OpenAsync();
        bench.Controller.AskGroupCollection();
        Assert.Null(bench.Controller.Making);
        bench.Controller.SetGroup("News");
        bench.Controller.AskGroupCollection();
        var dialog = bench.Controller.Making!;
        Assert.Equal(("Create collection from News", "News", true), (dialog.Title, dialog.Name, dialog.Follows));
        dialog.SetName("");
        await dialog.SubmitAsync();
        Assert.Equal("Enter a name.", dialog.Error);
        dialog.SetName("Headlines");
        dialog.SetFollows(false);
        bench.Server.Intercept = (op, _) => op.StartsWith("POST") ? Answer(AdminTvServer.Problem(409, "conflict", "Too many.")) : ServerAnswers;
        await dialog.SubmitAsync();
        Assert.Equal("Collection limit reached (200). Delete a collection to add another.", dialog.Error);
        bench.Server.Intercept = (_, _) => ServerAnswers;
        await dialog.SubmitAsync();
        AdminTvSourceChannelsBench.Same("""{"name":"Headlines","channel_order":"number","from_group":{"source_id":"s1","group":"News"}}""", bench.Server.Writes.Last().Body);
        Assert.Equal(["Success: Created Headlines"], bench.Said);
        Assert.Null(bench.Controller.Making);
    }, AdminTvSourceChannelsServer.Many());

    // --- Leaving -------------------------------------------------------------------------------------

    [Fact]
    public void LeavingEndsEveryReadAndLetsAWriteLand() => Run(async bench =>
    {
        await bench.OpenAsync();
        var answer = new TaskCompletionSource();
        bench.Server.Intercept = async (op, _) => { if (op.EndsWith("/switch")) await answer.Task; return null; };
        bench.Controller.ChooseRow(bench.Shown("ch-1"), true, false);
        var switching = bench.Controller.EnableAsync();
        var changes = 0;
        bench.Controller.Changed += () => changes++;
        bench.Controller.Dispose();
        answer.SetResult();
        await switching;
        Assert.True(bench.Server.Row("ch-1").Enabled);
        Assert.Equal(["Success: Enabled 1 channel"], bench.Said);
        Assert.Equal((0, 0, 1), (changes, bench.SourceAsked, bench.Server.Reads.Count));
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LeavingThePageReleasesItsLeaseButNotRunningWrites(bool retire) => Run(async bench =>
    {
        bench.Server.Guides.Add(AdminTvSourceChannelsServer.Guide());
        await bench.OpenAsync();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bench.Server.Intercept = async (op, _) =>
        {
            if (op.EndsWith("/switch") || op.EndsWith("/guide")) await release.Task;
            return null;
        };
        bench.Controller.ChooseRow(bench.Shown("ch-1"), true, false);
        var switching = bench.Controller.EnableAsync();
        var picking = bench.Controller.OpenPicker(bench.Shown("ch-2"))!.PickNoneAsync();
        await UntilAsync(() => bench.Server.Writes.Count == 2, "both writes");
        // AdminTvSourcesPage.Clear disposes the section and its page lease, not the authority.
        bench.Controller.Dispose();
        bench.Lease.Dispose();
        if (retire) bench.Authority.Retire();
        release.SetResult();
        await Task.WhenAll(switching, picking);
        Assert.Equal(!retire, bench.Server.Row("ch-1").Enabled);
        Assert.Equal(retire ? "none" : "off", bench.Server.Row("ch-2").Match);
        Assert.Equal(0, bench.SourceAsked);
        if (retire) Assert.Empty(bench.Toasts);
        else
        {
            Assert.Contains("Success: Enabled 1 channel", bench.Said);
            Assert.Contains("Success: Channel saved", bench.Said);
        }
    });

    [Fact]
    public void NothingGoesOnOnceTheAdministratorsAuthorityEnded() => Run(async bench =>
    {
        await bench.OpenAsync();
        bench.Kit.SetRole("user");
        Assert.False(bench.Lease.IsCurrent);
        var asked = bench.Server.Asked.Count;
        await bench.Controller.SetOnAsync(bench.Shown("ch-1"), true);
        bench.Controller.SetState(AdminTvSourceChannelState.Off);
        await bench.Controller.RefreshGuidesAsync();
        await AdminTvPage.RestAsync();
        Assert.Equal(asked, bench.Server.Asked.Count);
        Assert.Empty(bench.Toasts);
    });
}
