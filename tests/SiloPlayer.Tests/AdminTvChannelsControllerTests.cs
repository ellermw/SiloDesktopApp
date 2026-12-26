using System.Text.Json.Nodes;
using SiloPlayer.Core.Services.Admin;

namespace SiloPlayer.Tests;

/// <summary>The Channels page's lists, filters and actions (WebUI <c>adminChannelsPaging.test.tsx</c>, <c>adminChannelsBulk.test.tsx</c>, <c>channelNumbers.test.tsx</c>).</summary>
public sealed class AdminTvChannelsControllerTests
{
    private static void Run(Func<AdminTvPage, Task> test, AdminTvServer? server = null) => AdminTvPump.Run(async () =>
    {
        using var page = new AdminTvPage(server);
        await test(page);
    });

    private static void Same(string expected, JsonObject? actual) => Assert.True(JsonNode.DeepEquals(JsonNode.Parse(expected), actual), actual?.ToJsonString());

    /// <summary>Waits until the changes are worked out, and looks at what was asked for.</summary>
    private static async Task AskedAsync(AdminTvPage page, string expected)
    {
        await AdminTvPage.UntilAsync(() => page.Controller.Numbering is { Working: false }, "the numbers");
        Same(expected, page.WritesOf("/numbers").Last().Body);
    }

    // --- Pages and filters --------------------------------------------------------

    [Fact]
    public void OpensOnTheChannelsThatAreOnWithOneReadOfOnePage() => Run(async page =>
    {
        page.Controller.Open();
        Assert.True(page.Controller.IsFirstLoad);
        await page.SettleAsync();
        var read = Assert.Single(page.Server.Reads);
        Assert.Equal(["50", "number", "true"], new[] { read["limit"][0], read["sort"][0], read["available"][0] });
        Assert.Equal(50, page.Controller.Rows.Count);
        Assert.Equal("live-2", page.Controller.Rows[0].Id);
        Assert.Equal(("910", 130L, 70L, 70L), (page.Controller.NextNumber, page.Controller.Counts!.Total, page.Controller.Counts.Available, page.Controller.Matching));
        Assert.Equal("Kids", page.Controller.CollectionNames!["3"]);
    });

    [Fact]
    public void PagesByTheServersCursorAndBackWithoutARead() => Run(async page =>
    {
        await page.OpenAllAsync();
        page.Controller.NextPage();
        // The page before stays until the next one is in.
        Assert.Equal("live-1", page.Controller.Rows[0].Id);
        Assert.False(page.Controller.Settled);
        Assert.False(page.Controller.CanGoNext);
        await page.SettleAsync();
        Assert.Equal("live-51", page.Controller.Rows[0].Id);
        Assert.Equal((2, 3L, 50L), (page.Controller.PageNumber, page.Controller.PageCount, page.Controller.RowsBefore));
        Assert.Equal(2, page.Server.Reads.Count);
        page.Controller.PreviousPage();
        Assert.True(page.Controller.Settled);
        Assert.Equal("live-1", page.Controller.Rows[0].Id);
        Assert.Equal(2, page.Server.Reads.Count);
        // Half a minute later it is shown at once and read again.
        page.Time.Advance(TimeSpan.FromSeconds(31));
        page.Controller.NextPage();
        Assert.Equal("live-51", page.Controller.Rows[0].Id);
        Assert.False(page.Controller.Settled);
        await page.SettleAsync();
        Assert.Equal(3, page.Server.Reads.Count);
    });

    [Fact]
    public void TheSearchIsSentOnceTypingRests() => Run(async page =>
    {
        await page.OpenAllAsync();
        page.Controller.ChooseWhole();
        Assert.Equal(130, page.Controller.ChosenCount);
        page.Controller.SetTyped("mea");
        // The screen says another search already: nothing of the whole lineup is chosen, and nothing can be done to it.
        Assert.False(page.Controller.SearchSent);
        Assert.Equal(0, page.Controller.ChosenCount);
        Assert.False(page.Controller.OffersWhole);
        page.Time.Advance(TimeSpan.FromMilliseconds(200));
        page.Controller.SetTyped("meadow ");
        page.Time.Advance(TimeSpan.FromMilliseconds(200));
        await AdminTvPage.RestAsync();
        Assert.Single(page.Server.Reads);
        page.Time.Advance(TimeSpan.FromMilliseconds(100));
        await page.SettleAsync();
        Assert.Equal(["meadow"], page.Server.LastRead["q"]);
        Assert.False(page.Server.LastRead.ContainsKey("cursor"));
        Assert.Equal(10, page.Controller.Rows.Count);
        Assert.False(page.Controller.HasPager);
    });

    [Fact]
    public void AFilterComeBackToStartsFromItsFirstPage() => Run(async page =>
    {
        await page.OpenAllAsync();
        page.Controller.NextPage();
        await page.SettleAsync();
        page.Controller.SetState(AdminTvChannelState.Off);
        await page.SettleAsync();
        Assert.Equal(60, page.Controller.Matching);
        page.Controller.ChooseWhole();
        page.Controller.SetState(AdminTvChannelState.All);
        await page.SettleAsync();
        Assert.Equal(1, page.Controller.PageNumber);
        Assert.Equal("live-1", page.Controller.Rows[0].Id);
        // And back: a whole choice has not returned behind the administrator's back.
        page.Controller.SetState(AdminTvChannelState.Off);
        await page.SettleAsync();
        Assert.Equal(0, page.Controller.ChosenCount);
    });

    [Fact]
    public void AGroupGoesWithItsSourceAndTheOrderStopsArranging() => Run(async page =>
    {
        await page.OpenAllAsync();
        await AdminTvPage.UntilAsync(() => page.Controller.Groups is { Loading: false }, "the groups");
        // The channels in no group are not one of them.
        Assert.Equal(["News"], page.Controller.Groups!.Names);
        Assert.False(page.Controller.Groups.Searchable);
        page.Controller.SetOrigin(AdminTvChannelOrigin.Source("src-1"));
        page.Controller.SetGroup("News");
        await page.SettleAsync();
        Assert.Equal(["src-1", "News"], new[] { page.Server.LastRead["source_id"][0], page.Server.LastRead["source_group"][0] });
        page.Controller.SetOrigin(AdminTvChannelOrigin.Virtual);
        await page.SettleAsync();
        Assert.False(page.Server.LastRead.ContainsKey("source_group"));
        Assert.Equal(["scheduled"], page.Server.LastRead["kind"]);
        Assert.Null(page.Controller.Groups);

        page.Controller.ToggleArranging();
        page.Controller.SetSort(AdminTvChannelSort.Name);
        Assert.False(page.Controller.Arranging);
        page.Controller.ToggleArranging();
        Assert.Equal(AdminTvChannelSort.Number, page.Controller.Sort);
    });

    [Fact]
    public void ACollectionDeletedElsewhereReadsAsAllOfThem() => Run(async page =>
    {
        await page.OpenAllAsync();
        page.Controller.SetCollection(AdminTvChannelCollection.One("3"));
        await page.SettleAsync();
        Assert.Equal(5, page.Controller.Rows.Count);
        page.Server.Collections = [];
        page.Controller.ChooseRow(page.Shown("live-2"), true, false);
        await page.Controller.DisableAsync();
        await AdminTvPage.UntilAsync(() => page.Controller.Rows.Count == 50, "every channel");
        Assert.Equal(AdminTvChannelCollection.All, page.Controller.Choice.Collection);
        Assert.False(page.Server.LastRead.ContainsKey("collection_id"));
    });

    [Fact]
    public void ALaterPageThatFailedIsReadAgainFromTheFirst() => Run(async page =>
    {
        await page.OpenAllAsync();
        page.Server.Intercept = (op, _) => op == "GET /api/v2/admin/tv/channels" && page.Controller.PageNumber == 2 ? AdminTvServer.Problem(400, "invalid_cursor", "The cursor cannot be used.") : null;
        page.Controller.NextPage();
        await AdminTvPage.UntilAsync(() => page.Controller.Failed, "the failure");
        Assert.Empty(page.Controller.Rows);
        Assert.Null(page.Controller.Counts);
        page.Server.Intercept = (_, _) => null;
        var hold = new TaskCompletionSource();
        page.Server.HeldChannels = hold.Task;
        var before = page.Server.Reads.Count;
        page.Controller.Retry();
        await AdminTvPage.UntilAsync(() => page.Server.Reads.Count > before, "the read");
        Assert.False(page.Server.LastRead.ContainsKey("cursor"));
        // The first page held from before is shown, but its next page is the cursor that failed.
        Assert.Equal("live-1", page.Controller.Rows[0].Id);
        Assert.False(page.Controller.CanGoNext);
        page.Server.HeldChannels = null;
        hold.SetResult();
        await page.SettleAsync();
        Assert.True(page.Controller.CanGoNext);
        Assert.Equal(before + 1, page.Server.Reads.Count);
    });

    [Fact]
    public void ASearchTheServerRefusesStaysToBeChanged() => Run(async page =>
    {
        await page.OpenAllAsync();
        page.Controller.SetTyped(new string('\u00E9', 150));
        page.Time.Advance(TimeSpan.FromMilliseconds(300));
        await AdminTvPage.UntilAsync(() => page.Controller.Failed, "the failure");
        Assert.Equal(150, page.Controller.Typed.Length);
        page.Controller.SetTyped("meadow");
        page.Time.Advance(TimeSpan.FromMilliseconds(300));
        await page.SettleAsync();
        Assert.False(page.Controller.Failed);
        Assert.Equal(10, page.Controller.Rows.Count);
    });

    [Fact]
    public void NewsOfTheLineupIsReadQuietlyAndWaitsForAnOpenDialog() => Run(async page =>
    {
        await page.OpenAllAsync();
        page.Server.Row("live-1").Name = "Renamed";
        page.Controller.HoldsNews = true;
        page.Controller.LineupChanged();
        page.Controller.LineupChanged();
        page.Time.Advance(TimeSpan.FromSeconds(3));
        await AdminTvPage.RestAsync();
        Assert.Single(page.Server.Reads);
        page.Controller.HoldsNews = false;
        page.Server.HeldChannels = Task.Delay(20);
        page.Time.Advance(TimeSpan.FromSeconds(1));
        await AdminTvPage.UntilAsync(() => page.Server.Reads.Count == 2, "the read");
        // Nothing on the page waits for it.
        Assert.True(page.Controller.Settled);
        await AdminTvPage.UntilAsync(() => page.Controller.Rows[0].Name == "Renamed", "the new name");
    });

    [Fact]
    public void NewsDuringASlowReadRequiresAnotherSnapshot() => Run(async page =>
    {
        await page.OpenAllAsync();
        var held = new TaskCompletionSource();
        var captured = false;
        page.Kit.Http.Respond = async (request, ct) =>
        {
            var answer = await page.Server.RespondAsync(request, ct);
            if (!captured && request.RequestUri!.AbsolutePath.EndsWith("/tv/channels"))
            {
                captured = true;
                await held.Task.WaitAsync(ct);
            }
            return answer;
        };
        page.Controller.NextPage();
        await AdminTvPage.UntilAsync(() => captured, "the old snapshot");
        page.Server.Row("live-51").Name = "Renamed";
        page.Controller.LineupChanged();
        page.Time.Advance(TimeSpan.FromSeconds(1));
        await AdminTvPage.UntilAsync(() => page.Kit.Http.Requests.Count(r => r.EndsWith("/tv/settings")) == 2, "the news");
        held.SetResult();
        await AdminTvPage.UntilAsync(() => page.Controller.Rows[0].Name == "Renamed", "a fresh snapshot");
        Assert.Equal(3, page.Server.Reads.Count);
    });

    [Fact]
    public void LosingTheLastSourceRemovesItsGroupAndWholeSelection() => Run(async page =>
    {
        await page.OpenAllAsync();
        await AdminTvPage.UntilAsync(() => page.Controller.Groups is { Loading: false }, "groups");
        page.Controller.SetOrigin(AdminTvChannelOrigin.Source("src-1"));
        page.Controller.SetGroup("News");
        await page.SettleAsync();
        page.Controller.NextPage();
        await page.SettleAsync();
        page.Controller.ChooseWhole();
        Assert.True(page.Controller.Selection.IsWhole);
        page.Server.Lineup.RemoveAll(row => row.SourceId != null);
        page.Server.Intercept = (op, _) => op.EndsWith("/tv/sources") ? AdminTvServer.Json(new() { ["items"] = new JsonArray() }) : null;
        page.Controller.LineupChanged();
        page.Time.Advance(TimeSpan.FromSeconds(1));
        await AdminTvPage.UntilAsync(() => page.Controller.Groups == null && page.Controller.Matching == 10, "the virtual lineup");
        Assert.Equal(AdminTvChannelOrigin.All, page.Controller.Choice.Origin);
        Assert.Null(page.Controller.Choice.Group);
        Assert.False(page.Controller.Selection.IsWhole);
        Assert.Equal(1, page.Controller.PageNumber);
        Assert.False(page.Server.LastRead.ContainsKey("source_group"));
    });

    [Fact]
    public void SourcePollKeepsTheOpenGroupSearchAndPageUntilThePickerCloses() => Run(async page =>
    {
        page.Server.Intercept = (op, _) => op.EndsWith("/groups") ? AdminTvServer.Json(new()
        {
            ["items"] = new JsonArray(new JsonObject { ["name"] = "Local News" }),
            ["page"] = new JsonObject { ["has_more"] = true, ["next_cursor"] = "g2" },
        }) : null;
        await page.OpenAllAsync();
        await AdminTvPage.UntilAsync(() => page.Controller.Groups is { CanGoNext: true }, "groups");
        page.Controller.HoldsNews = true;
        var groups = page.Controller.Groups!;
        var search = groups.SearchAsync("News");
        page.Time.Advance(TimeSpan.FromMilliseconds(250));
        await search;

        var source = new JsonObject { ["id"] = "src-1", ["name"] = "Made-up list", ["enabled"] = true, ["status"] = "ok",
            ["last_success_at"] = "2026-12-25T12:00:00.000Z" };
        page.Server.Intercept = (op, _) => op.EndsWith("/tv/sources")
            ? AdminTvServer.Json(new() { ["items"] = new JsonArray(source.DeepClone()) }) : null;
        await groups.NextAsync();
        page.Time.Advance(TimeSpan.FromSeconds(30));
        await AdminTvPage.UntilAsync(() => page.Controller.Sources!.Single().LastSuccessAt != null, "the applied refresh");
        Assert.Same(groups, page.Controller.Groups);
        Assert.Equal(("News", 2), (groups.Typed, groups.Page));
        Assert.Equal(["News"], groups.Names);

        page.Controller.HoldsNews = false;
        await AdminTvPage.UntilAsync(() => page.Controller.Groups is { Loading: false, Page: 1 }, "the deferred refresh");
        var refreshed = page.Controller.Groups;
        source["status"] = "failed";
        source["consecutive_failures"] = 2;
        page.Time.Advance(TimeSpan.FromSeconds(30));
        await AdminTvPage.UntilAsync(() => page.Controller.FailingSources.Count == 1, "the failure warning");
        Assert.Same(refreshed, page.Controller.Groups);
    });

    [Fact]
    public void GroupRefreshCanRetryAndReconcileADeletedGroupOnTheSameSource() => Run(async page =>
    {
        await page.OpenAllAsync();
        await AdminTvPage.UntilAsync(() => page.Controller.Groups is { Loading: false }, "groups");
        page.Controller.SetGroup("News");
        await page.SettleAsync();
        page.Server.Intercept = (op, _) => op.EndsWith("/groups") ? AdminTvServer.Problem(503, "unavailable", "Try later") : null;
        page.Controller.LineupChanged();
        page.Time.Advance(TimeSpan.FromSeconds(1));
        await AdminTvPage.UntilAsync(() => page.Controller.Groups is { Failed: true }, "failed refresh");
        Assert.Equal("News", page.Controller.Choice.Group);
        page.Server.Intercept = (op, _) => op.EndsWith("/groups") ? AdminTvServer.Json(new()
        {
            ["items"] = new JsonArray(new JsonObject { ["name"] = "Movies" }),
        }) : null;
        await page.Controller.Groups!.RetryAsync();
        await page.SettleAsync();
        Assert.Equal(["Movies"], page.Controller.Groups.Names);
        Assert.Null(page.Controller.Choice.Group);
        Assert.False(page.Server.LastRead.ContainsKey("source_group"));
    });

    [Fact]
    public void AServerWithoutLiveChannelsHasNoSourcesAndNoGroups() => Run(async page =>
    {
        page.Server.HasLivePart = false;
        page.Server.LiveEnabled = false;
        page.Controller.Open(new() { State = AdminTvChannelState.All, Origin = AdminTvChannelOrigin.Source("src-9"), Group = "News" });
        await page.SettleAsync();
        await AdminTvPage.UntilAsync(() => !page.Controller.HasLivePart, "the answer");
        await page.SettleAsync();
        Assert.Equal(AdminTvChannelOrigin.All, page.Controller.Choice.Origin);
        Assert.Null(page.Controller.Groups);
        Assert.Null(page.Controller.Choice.Group);
        Assert.False(page.Server.LastRead.ContainsKey("source_group"));
        Assert.Null(page.Controller.Error);
        Assert.Empty(page.Controller.FailingSources);
    });

    [Fact]
    public void LeavingEndsEveryReadAndLosingTheAuthorityClearsThePage() => Run(async page =>
    {
        await page.OpenAllAsync();
        page.Controller.SetTyped("meadow");
        page.Controller.Suspend();
        page.Time.Advance(TimeSpan.FromMinutes(5));
        await AdminTvPage.RestAsync();
        var requests = page.Kit.Http.Requests.Count;
        Assert.Empty(page.Controller.Rows);
        // Back on the page, the search typed is sent.
        page.Controller.Open();
        await page.SettleAsync();
        Assert.Equal(["meadow"], page.Server.LastRead["q"]);
        Assert.True(page.Kit.Http.Requests.Count > requests);

        var retired = 0;
        page.Controller.Retired += () => retired++;
        page.Kit.SetRole("user");
        await AdminTvPage.RestAsync();
        Assert.Equal(1, retired);
        Assert.Empty(page.Controller.Rows);
    });

    // --- What is on ---------------------------------------------------------------

    [Fact]
    public void WhatIsOnIsOneReadTwiceAMinute() => Run(async page =>
    {
        page.Server.OnNow = new JsonArray(new JsonObject
        {
            ["channel"] = new JsonObject { ["id"] = "live-2" },
            ["now"] = new JsonObject { ["program"] = new JsonObject { ["title"] = "Morning Show", ["start_at"] = "2026-12-25T12:00:00.000Z", ["end_at"] = "2026-12-25T13:00:00.000Z" } },
        });
        page.Server.OnNowMore = true;
        int Reads() => page.Kit.Http.Requests.Count(request => request.StartsWith("GET /api/v2/tv/on-now"));
        page.Controller.Open();
        await page.SettleAsync();
        await AdminTvPage.UntilAsync(() => page.Controller.AiringOf(page.Shown("live-2")).Known, "what is on");
        Assert.Contains("GET /api/v2/tv/on-now?limit=100&from_number=2", page.Kit.Http.Requests);
        Assert.Equal(new("Morning Show", 0.5), page.Controller.AiringOf(page.Shown("live-2")).Airing);
        Assert.Equal((true, null), page.Controller.AiringOf(page.Shown("live-4")));
        Assert.Equal(1, Reads());
        page.Time.Advance(TimeSpan.FromSeconds(30));
        await AdminTvPage.UntilAsync(() => Reads() == 2, "the next read");
        page.Controller.Suspend();
        page.Time.Advance(TimeSpan.FromMinutes(2));
        await AdminTvPage.RestAsync();
        Assert.Equal(2, Reads());
    });

    [Fact]
    public void ReadsNothingAgainByItselfWhileTheWindowIsHidden() => Run(async page =>
    {
        int Reads(string path) => page.Kit.Http.Requests.Count(request => request.StartsWith("GET " + path));
        page.Controller.Open();
        await page.SettleAsync();
        // What the page opens with has to be answered, not only asked for. The groups are read once the sources are there, and their address starts as the
        // sources' does: a count taken before them finds a first read as one too many. And what is read again waits from its answer on: an answer that
        // comes after the clock was moved starts a wait that nothing here ends.
        await AdminTvPage.UntilAsync(() => page.Controller is { IsOpening: false, Groups.Loading: false } && page.Controller.AiringOf(page.Controller.Rows[0]).Known, "what the page opens with");
        Assert.Equal((1, 2), (Reads("/api/v2/tv/on-now"), Reads("/api/v2/admin/tv/sources")));
        page.Controller.Shown = false;
        var sources = Reads("/api/v2/admin/tv/sources");
        page.Time.Advance(TimeSpan.FromSeconds(31));
        await AdminTvPage.RestAsync();
        Assert.Equal((1, sources), (Reads("/api/v2/tv/on-now"), Reads("/api/v2/admin/tv/sources")));
        // Back in sight, what is late is read at once, and once.
        page.Controller.Shown = true;
        await AdminTvPage.UntilAsync(() => Reads("/api/v2/tv/on-now") == 2 && Reads("/api/v2/admin/tv/sources") == sources + 1, "the late reads");
        await AdminTvPage.RestAsync();
        Assert.Equal((2, sources + 1), (Reads("/api/v2/tv/on-now"), Reads("/api/v2/admin/tv/sources")));
    });

    // --- Drawing the page ----------------------------------------------------------

    [Fact]
    public void OpeningEndsOnceEverythingThatDecidesTheLayoutWasAnswered() => Run(async page =>
    {
        Assert.True(page.Controller.IsOpening);
        page.Controller.Open();
        Assert.True(page.Controller.IsOpening);
        await AdminTvPage.UntilAsync(() => !page.Controller.IsOpening, "the answers");
        Assert.NotEmpty(page.Controller.Rows);
        Assert.NotNull(page.Controller.Settings);
        Assert.NotNull(page.Controller.Collections);
        page.Controller.Suspend();
        Assert.True(page.Controller.IsOpening);
    });

    [Fact]
    public void AnAnswerThatFailedDoesNotKeepThePageFromOpening()
    {
        var server = AdminTvServer.WithLineup();
        server.HasLivePart = false;
        Run(async page =>
        {
            page.Controller.Open();
            await AdminTvPage.UntilAsync(() => !page.Controller.IsOpening, "the answers");
            Assert.False(page.Controller.HasLivePart);
        }, server);
    }

    [Fact]
    public void ChannelsMadeElsewhereAreReadAndTheirWarningsSaid() => Run(async page =>
    {
        await page.OpenAllAsync();
        page.Server.Lineup.Add(new() { Id = "sched-11", Name = "Comedy", Number = "0", Etag = "\"s11\"", HasRule = true });
        page.Controller.ChannelsMade(["schedule_not_built", "unknown_to_this_app"]);
        Assert.Equal([AdminTvChannelsText.T("warning.scheduleNotBuilt")], page.Controller.Warnings);
        await AdminTvPage.UntilAsync(() => page.Controller.Rows[0].Id == "sched-11", "the new channel");
    });

    // --- Enable and disable -------------------------------------------------------

    [Fact]
    public void TurnsEverythingAFilterKeepsOnByThatFilter() => Run(async page =>
    {
        await page.OpenAllAsync();
        page.Controller.SetState(AdminTvChannelState.Off);
        await page.SettleAsync();
        Assert.True(page.Controller.OffersWhole);
        page.Controller.ChooseWhole();
        Assert.Equal(60, page.Controller.ChosenCount);
        Assert.False(page.Controller.Selection.CanDelete);
        await page.Controller.EnableAsync();
        Same("""{"enabled":true,"filter":{"enabled":false},"expected_matched":60}""", Assert.Single(page.Server.Writes).Body);
        Assert.Equal("Enabled 60 channels", page.Toasts[0].Message);
        Assert.Equal(0, page.Controller.ChosenCount);
        // The list is read again: nothing is off now.
        await page.SettleAsync();
        Assert.Empty(page.Controller.Rows);
        Assert.False(page.Controller.OffersWhole);
    });

    [Fact]
    public void GoesBackToTheFirstPageWhenTheOneShownHasEmptied() => Run(async page =>
    {
        await page.OpenAllAsync();
        page.Controller.SetState(AdminTvChannelState.Off);
        await page.SettleAsync();
        page.Controller.NextPage();
        await page.SettleAsync();
        Assert.Equal(10, page.Controller.Rows.Count);
        page.Controller.ChooseWhole();
        await page.Controller.EnableAsync();
        await AdminTvPage.UntilAsync(() => page.Controller is { Settled: true, PageNumber: 1, Matching: 0 }, "the first page");
        Assert.False(page.Controller.HasPager);
    });

    [Fact]
    public void SaysWhatASwitchLeftUndoneAndKeepsItChosen() => Run(async page =>
    {
        await page.OpenAllAsync();
        page.Controller.SetState(AdminTvChannelState.Off);
        await page.SettleAsync();
        page.Controller.ChooseWhole();
        page.Server.SwitchFails = [("source_gone", "src-1", 25), ("changed_meanwhile", null, 2)];
        await page.Controller.EnableAsync();
        Assert.Equal(
            "Enabled 33 channels\n25 channels in Made-up list could not be updated. The source no longer exists.\n2 channels could not be updated. Modified by another edit. Try again.",
            page.Controller.Error);
        Assert.Empty(page.Toasts);
        await page.SettleAsync();
        Assert.Equal(27, page.Controller.ChosenCount);
    });

    [Fact]
    public void ChannelsPickedByHandAreEditedAsTheyAreNow() => Run(async page =>
    {
        await page.OpenAllAsync();
        page.Controller.ChooseRow(page.Shown("live-2"), true, false);
        page.Controller.NextPage();
        await page.SettleAsync();
        page.Controller.ChooseRow(page.Shown("live-52"), true, false);
        Assert.Equal((2L, 1), (page.Controller.ChosenCount, page.Controller.ChosenElsewhere));
        // Someone renames the first one meanwhile: it has another validator, and is still on.
        page.Server.Row("live-2").Etag = "\"l2-renamed\"";
        await page.Controller.DisableAsync();
        // Only the row that is not on this page is read again.
        Assert.Equal(["live-2"], Assert.Single(page.Server.Reads, read => read.ContainsKey("ids"))["ids"]);
        Same("""{"items":[{"id":"live-2","etag":"\"l2-renamed\"","enabled":false},{"id":"live-52","etag":"\"l52\"","enabled":false}]}""", Assert.Single(page.Server.Writes).Body);
        Assert.Equal("Disabled 2 channels", page.Toasts.Single().Message);
        Assert.Single(page.Controller.Warnings);
    });

    [Fact]
    public void OneStaleChannelChangesNothingAndKeepsTheSelection() => Run(async page =>
    {
        await page.OpenAllAsync();
        page.Controller.ChooseRow(page.Shown("live-1"), true, false);
        page.Controller.ChooseRow(page.Shown("live-3"), true, false);
        page.Server.Row("live-3").Etag = "\"other\"";
        await page.Controller.EnableAsync();
        Assert.StartsWith("A selected channel was modified elsewhere.", page.Controller.Error);
        Assert.Equal(2, page.Controller.ChosenCount);
        Assert.False(page.Server.Row("live-1").Enabled);
        // The list was read again, so the next try has the validator it has now.
        await page.SettleAsync();
        await page.Controller.EnableAsync();
        Assert.True(page.Server.Row("live-3").Enabled);
        Assert.Null(page.Controller.Error);

        page.Controller.ChooseRow(page.Shown("live-2"), true, false);
        await page.SettleAsync();
        await page.Controller.EnableAsync();
        Assert.Equal("All selected channels are already enabled.", page.Controller.Notice);
        Assert.Equal(1, page.Controller.ChosenCount);
    });

    [Fact]
    public void AsksBeforeAWatchedChannelIsTurnedOffAndNotForOneNobodyWatches() => Run(async page =>
    {
        page.Server.Watched = ["live-2"];
        await page.OpenAllAsync();
        page.Controller.ChooseRow(page.Shown("live-2"), true, false);
        await page.Controller.DisableAsync();
        Assert.Empty(page.Server.Writes);
        Assert.Equal((1L, AdminTvWatchingState.Known, 1), (page.Controller.AskingOffCount, page.Controller.WatchingState, page.Controller.Watching));
        page.Controller.CloseOff();
        Assert.Null(page.Controller.AskingOff);
        page.Controller.ClearChosen();
        page.Controller.ChooseRow(page.Shown("live-4"), true, false);
        await page.Controller.DisableAsync();
        Assert.Null(page.Controller.AskingOff);
        Assert.Single(page.Server.Writes);
    });

    [Fact]
    public void AsksBeforeEveryChannelOfAShortLineupIsTurnedOff()
    {
        var server = AdminTvServer.WithLineup();
        server.Lineup.RemoveRange(3, server.Lineup.Count - 3);
        Run(async page =>
        {
            await page.OpenAllAsync();
            page.Controller.ChoosePage(true);
            await page.Controller.DisableAsync();
            Assert.Equal(3, page.Controller.AskingOffCount);
            await page.Controller.ConfirmOffAsync();
            Assert.Null(page.Controller.AskingOff);
            Assert.Single(page.Server.Writes);
        }, server);
    }

    [Fact]
    public void ShowSharedCannotRedirectAPendingDisable() => Run(async page =>
    {
        await page.OpenAllAsync();
        var held = new TaskCompletionSource();
        page.Server.HeldStreams = held.Task;
        page.Controller.ChooseRow(page.Shown("live-2"), true, false);
        var disabling = page.Controller.DisableAsync();
        await AdminTvPage.UntilAsync(() => page.Kit.Http.Requests.Any(r => r.EndsWith("/tv/streams")), "viewer lookup");
        page.Controller.StartOver(AdminTvChannelState.Shared);
        page.Controller.ClearChosen();
        page.Controller.ChooseRow(page.Shown("live-4"), true, false);
        Assert.True(page.Controller.Working);
        Assert.Equal(AdminTvChannelState.All, page.Controller.Choice.State);
        held.SetResult();
        await disabling;
        Assert.False(page.Server.Row("live-2").Enabled);
        Assert.True(page.Server.Row("live-4").Enabled);
        Assert.Single(page.Server.Writes);
    });

    [Fact]
    public void ATimedOutBulkWriteIsNotReplayedAndTheListIsReadAgain() => Run(async page =>
    {
        await page.OpenAllAsync();
        page.Controller.ChooseRow(page.Shown("live-1"), true, false);
        page.Server.Intercept = (op, _) => op.EndsWith("/bulk") ? throw new TaskCanceledException() : null;
        await page.Controller.EnableAsync();
        await page.SettleAsync();
        Assert.Equal(AdminTvChannelsText.T("channels.writeTimeout"), page.Controller.Error);
        Assert.Single(page.Server.Writes);
        Assert.Equal(2, page.Server.Reads.Count);
    });

    [Fact]
    public void AServerSlowToSayWhoWatchesIsNotWaitedFor() => Run(async page =>
    {
        var streams = new TaskCompletionSource();
        page.Server.HeldStreams = streams.Task;
        page.Server.Watched = ["live-2", "live-9"];
        await page.OpenAllAsync();
        page.Controller.ChooseRow(page.Shown("live-2"), true, false);
        var asking = page.Controller.DisableAsync();
        Assert.True(page.Controller.Working);
        await AdminTvPage.RestAsync();
        page.Time.Advance(TimeSpan.FromSeconds(2));
        await asking;
        Assert.Equal(AdminTvWatchingState.Checking, page.Controller.WatchingState);
        streams.SetResult();
        await AdminTvPage.UntilAsync(() => page.Controller.WatchingState == AdminTvWatchingState.Known, "who watches");
        Assert.Equal(1, page.Controller.Watching);
    });

    [Fact]
    public void AsksAgainWithTheNewCountWhenTheListIsNoLongerTheOneShown() => Run(async page =>
    {
        await page.OpenAllAsync();
        page.Controller.SetTyped("harbour");
        page.Time.Advance(TimeSpan.FromMilliseconds(300));
        await page.SettleAsync();
        page.Server.Watched = ["live-3", "sched-1"];
        page.Controller.ChooseWhole();
        await page.Controller.DisableAsync();
        await AdminTvPage.UntilAsync(() => page.Controller.WatchingState == AdminTvWatchingState.Known, "who watches");
        // One of them the search does not hold.
        Assert.Equal((120L, 1), (page.Controller.AskingOffCount, page.Controller.Watching));
        page.Server.Lineup.RemoveAt(0);
        await page.Controller.ConfirmOffAsync();
        Assert.StartsWith("The channel list changed, so nothing was updated.", page.Controller.AskingOff!.Error);
        Assert.Equal(119, page.Controller.AskingOffCount);
        Assert.Empty(page.Toasts);
        await AdminTvPage.UntilAsync(() => page.Controller.CanConfirmOff, "the count");
        await page.Controller.ConfirmOffAsync();
        Assert.Equal(["120", "119"], page.WritesOf("/switch").Select(write => write.Body!["expected_matched"]!.ToJsonString()));
        Assert.Null(page.Controller.AskingOff);
    });

    [Fact]
    public void SaysThatAnotherSwitchIsRunningAndThatNothingIsLeft() => Run(async page =>
    {
        await page.OpenAllAsync();
        page.Controller.ChooseWhole();
        page.Server.Intercept = (op, _) => op.EndsWith("/switch") ? AdminTvServer.Problem(409, "conflict", "Another switch is running.", "switch_running") : null;
        await page.Controller.EnableAsync();
        Assert.Equal("Another bulk update is already in progress. Try again shortly.", page.Controller.Error);
        Assert.Equal(130, page.Controller.ChosenCount);
        page.Server.Intercept = (_, _) => null;
        page.Server.Lineup.Clear();
        await page.SettleAsync();
        await page.Controller.EnableAsync();
        Assert.Equal(("No channels remaining to update.", null), (page.Controller.Notice, page.Controller.Error));
        Assert.Equal(0, page.Controller.ChosenCount);
    });

    [Fact]
    public void ASecondPressWhileAnActionRunsDoesNothing() => Run(async page =>
    {
        await page.OpenAllAsync();
        page.Controller.ChooseRow(page.Shown("live-1"), true, false);
        var first = page.Controller.EnableAsync();
        var second = page.Controller.EnableAsync();
        page.Controller.ChooseRow(page.Shown("live-3"), true, false);
        Assert.False(page.Controller.CanToggle(page.Shown("live-3")));
        await Task.WhenAll(first, second);
        Assert.Single(page.Server.Writes);
    });

    [Fact]
    public void SaysHowManyOfThoseEnabledShareANumberAndShowsThem() => Run(async page =>
    {
        page.Server.Row("live-1").Number = "2";
        await page.OpenAllAsync();
        page.Controller.ChooseRow(page.Shown("live-1"), true, false);
        await page.Controller.EnableAsync();
        await AdminTvPage.UntilAsync(() => page.Toasts.Count == 2, "the warning");
        var warning = page.Toasts.Single(toast => toast.Kind == AdminTvToastKind.Warning);
        Assert.StartsWith("1 channel now shares its number", warning.Message);
        Assert.Equal((true, 15_000, "Show them"), (warning.ShowsShared, warning.DurationMs, warning.ActionLabel));
        var asked = Assert.Single(page.Server.Reads, read => read.ContainsKey("shares_number"));
        Assert.Equal(["live-1", "1"], new[] { asked["ids"].Single(), asked["limit"][0] });

        page.Controller.StartOver(AdminTvChannelState.Shared);
        await page.SettleAsync();
        Assert.Equal(["live-1", "live-2"], page.Controller.Rows.Select(row => row.Id));
        // A place is picked among every channel turned on, not only those.
        page.Controller.StartMoving(page.Controller.Rows[0]);
        Assert.Equal(AdminTvChannelState.On, page.Controller.Choice.State);
    });

    // --- Delete and duplicate -----------------------------------------------------

    [Fact]
    public void DeletesEverythingAFilterKeepsOnlyAtTheCountItWasAskedAbout() => Run(async page =>
    {
        page.Server.Lineup.RemoveAll(row => row.SourceId != null);
        for (var i = 0; i < 50; i++) page.Server.Lineup.Add(new() { Id = "x" + i, Name = "Quarry " + i, Number = (2000 + i).ToString(), Etag = "\"x\"", HasRule = true });
        await page.OpenAllAsync();
        page.Controller.SetOrigin(AdminTvChannelOrigin.Virtual);
        await page.SettleAsync();
        page.Controller.ChooseWhole();
        page.Controller.AskDelete();
        Assert.True(page.Controller.CanConfirmDelete);
        page.Server.Lineup.RemoveAt(0);
        await page.Controller.ConfirmDeleteAsync();
        Assert.True(page.Controller.AskingDelete);
        Assert.StartsWith("The channel list changed", page.Controller.DeleteRefusal);
        Assert.Equal(59, page.Controller.ChosenCount);

        page.Server.DeleteFails = 9;
        await AdminTvPage.UntilAsync(() => page.Controller.CanConfirmDelete, "the count");
        await page.Controller.ConfirmDeleteAsync();
        Assert.False(page.Controller.AskingDelete);
        Assert.Equal("Deleted 50 of 59 channels before stopping. Something went wrong. Try again. Remaining channels are still selected.", page.Controller.Error);
        Assert.Empty(page.Toasts);
        // What is left is still chosen, to be sent again.
        await page.SettleAsync();
        Assert.Equal(9, page.Controller.ChosenCount);
        Same("""{"filter":{"kind":"scheduled"},"expected_matched":59}""", page.WritesOf("/delete").Last().Body);
    });

    [Fact]
    public void DeletesOnlyTheVersionsThatWereChosen() => Run(async page =>
    {
        page.Server.Lineup.RemoveAll(row => row.SourceId != null);
        await page.OpenAllAsync();
        foreach (var id in new[] { "sched-1", "sched-2", "sched-3" }) page.Controller.ChooseRow(page.Shown(id), true, false);
        page.Controller.AskDelete();
        page.Server.Row("sched-1").Etag = "\"changed\"";
        await page.Controller.ConfirmDeleteAsync();
        // Refused, and the channel named and let go: pressing Delete again would be refused again.
        Assert.Equal("No channels were deleted. Meadow 1 was modified elsewhere and deselected. Review it before deleting.", page.Controller.DeleteRefusal);
        Assert.True(page.Controller.AskingDelete);
        Assert.Equal(["sched-2", "sched-3"], page.Controller.Selection.Ids);

        page.Server.Row("sched-3").Etag = "\"changed\"";
        await page.Controller.ConfirmDeleteAsync();
        Assert.False(page.Controller.AskingDelete);
        Assert.Equal("Deleted 1 of 2 channels before stopping. Meadow 3 was modified elsewhere and deselected. Review it before deleting.", page.Controller.Error);
        Assert.Equal(["\"s1\"", "\"s2\"", "\"s3\""], page.Server.IfMatch);
        Assert.DoesNotContain(page.Server.Lineup, row => row.Id == "sched-2");
    });

    [Fact]
    public void ACopyIsMadeUntilTheServerHoldsAsManyAsItAllows() => Run(async page =>
    {
        page.Server.Lineup.RemoveAll(row => row.SourceId != null);
        await page.OpenAllAsync();
        Assert.Equal("copy-1", await page.Controller.DuplicateAsync(page.Shown("sched-1")));
        Assert.Equal("Duplicated as Meadow 1 (copy) (disabled by default).", page.Toasts.Single().Message);
        page.Server.Intercept = (op, _) => op.EndsWith("/duplicate") ? AdminTvServer.Problem(409, "conflict", "Too many.") : null;
        Assert.Null(await page.Controller.DuplicateAsync(page.Shown("sched-1")));
        Assert.StartsWith("Virtual channel limit reached (500).", page.Controller.Error);
    });

    // --- Moving and numbering -----------------------------------------------------

    [Fact]
    public void ShowsEveryChangeBeforeItSavesExactlyThatAndUndoesIt() => Run(async page =>
    {
        await page.OpenAllAsync();
        page.Controller.SetTyped("harbour");
        page.Time.Advance(TimeSpan.FromMilliseconds(300));
        await page.SettleAsync();
        page.Controller.ChooseRow(page.Shown("live-2"), true, false);
        await page.Controller.StartMovingChosenAsync();
        Assert.Equal("Moving Harbour 002", page.Controller.PlacingTitle);
        // The search is out of the way while a place is picked.
        Assert.Equal(("", AdminTvChannelState.On), (page.Controller.Typed, page.Controller.Choice.State));
        await page.SettleAsync();
        // Not after itself.
        Assert.False(page.Controller.CanPlaceAfter(page.Shown("live-2")));
        page.Controller.PlaceAfter(page.Shown("live-8"));
        Assert.True(page.Controller.Numbering!.Working);
        await AdminTvPage.UntilAsync(() => page.Controller.Numbering is { CanSave: true }, "the numbers");
        Assert.Equal((1, 1), (page.Controller.Numbering!.Others, page.Controller.Numbering.Unfollowing));
        Assert.Equal(["live-8", "live-2", "live-9"], page.Controller.Numbering.Runs.SelectMany(run => run.Lines).Select(line => line.Change?.ChannelId ?? line.Stays!.Id));

        await page.Controller.SaveNumbersAsync();
        Same("""{"channel_ids":["live-2"],"place":{"after":"live-8"},"plan":"p1"}""", page.WritesOf("/numbers").Last().Body);
        Assert.Null(page.Controller.Numbering);
        Assert.Null(page.Controller.Placing);
        Assert.Equal(("harbour", AdminTvChannelState.All), (page.Controller.Typed, page.Controller.Choice.State));
        Assert.Equal(0, page.Controller.ChosenCount);
        var toast = page.Toasts.Single();
        Assert.Equal(("2 channel numbers changed", "Undo", 15_000), (toast.Message, toast.ActionLabel, toast.DurationMs));
        // The page may be gone when it is undone.
        page.Controller.Suspend();
        await toast.Action!();
        Same("""{"restore":[{"channel_id":"live-2","number":"2","from":"9","follows_source":true},{"channel_id":"live-9","number":"9","from":"10","follows_source":true}]}""",
            page.WritesOf("/numbers").Last().Body);
        Assert.Equal("Channel numbers put back", page.Toasts.Last().Message);
    });

    [Fact]
    public void SavesNothingWhenTheNumbersChangedMeanwhile() => Run(async page =>
    {
        await page.OpenAllAsync();
        page.Controller.StartMoving(page.Shown("live-2"));
        page.Controller.PlaceAt(2001);
        await AdminTvPage.UntilAsync(() => page.Controller.Numbering is { CanSave: true }, "the numbers");
        page.Server.Plan = "p2";
        await page.Controller.SaveNumbersAsync();
        Assert.StartsWith("Channel numbers changed while this was open. Nothing was saved.", page.Controller.Numbering!.Error);
        Assert.True(page.Controller.Numbering.CanSave);
        // Those that changed left nothing to save: no second save is asked for.
        page.Server.Plan = "p3";
        page.Server.Changes = [];
        await page.Controller.SaveNumbersAsync();
        Assert.True(page.Controller.Numbering is { NothingToDo: true, CanSave: false, Error: null, Saving: false });
        page.Controller.CloseNumbering();
        Assert.NotNull(page.Controller.Placing);
        page.Controller.StopPlacing();
        Assert.Equal(AdminTvChannelState.All, page.Controller.Choice.State);
    });

    [Fact]
    public void EverythingChosenIsMovedByItsIdsAndIsChosenAgainWhenItIsCalledOff() => Run(async page =>
    {
        await page.OpenAllAsync();
        page.Controller.SetState(AdminTvChannelState.Off);
        await page.SettleAsync();
        page.Controller.ChooseWhole();
        await page.Controller.StartMovingChosenAsync();
        Assert.Equal(60, page.Controller.Placing!.Ids.Count);
        Assert.Contains("GET /api/v2/admin/tv/channel-ids?enabled=false&limit=10000", page.Kit.Http.Requests);
        Assert.False(page.Controller.Selection.IsWhole);
        await page.SettleAsync();
        page.Controller.StopPlacing();
        await page.SettleAsync();
        Assert.Equal((60L, AdminTvChannelState.Off), (page.Controller.ChosenCount, page.Controller.Choice.State));
        page.Server.Lineup.Clear();
        await page.Controller.StartMovingChosenAsync();
        Assert.Equal("No channels remaining to update.", page.Controller.Notice);
        Assert.Null(page.Controller.Placing);
    });

    [Fact]
    public void ADroppedRowGoesBesideTheOneItLandsOn() => Run(async page =>
    {
        await page.OpenAllAsync();
        page.Controller.ToggleArranging();
        await page.Controller.DropAsync(0, 3);
        await AskedAsync(page, """{"channel_ids":["live-1"],"place":{"after":"live-4"}}""");
        page.Controller.SetNumberingSide(false);
        await AskedAsync(page, """{"channel_ids":["live-1"],"place":{"before":"live-4"}}""");
        page.Controller.CloseNumbering();
        // One of several ticked: they go together, in the lineup's order.
        page.Controller.ChooseRow(page.Shown("live-6"), true, false);
        page.Controller.ChooseRow(page.Shown("live-3"), true, false);
        await page.Controller.DropAsync(5, 0);
        await AskedAsync(page, """{"channel_ids":["live-3","live-6"],"place":{"before":"live-1"}}""");
        page.Controller.CloseNumbering();
        // None there that stays: a place is picked for them.
        page.Controller.ChoosePage(true);
        await page.Controller.DropAsync(0, 1);
        Assert.Equal(50, page.Controller.Placing!.Ids.Count);
        page.Controller.StopPlacing();
        await page.SettleAsync();
        page.Controller.ClearChosen();
        page.Controller.AskSourceNumber(page.Shown("live-1"));
        await AskedAsync(page, """{"channel_ids":["live-1"],"place":{"source":true}}""");
    });

    // --- Add to a collection --------------------------------------------------------

    [Fact]
    public void AddsThoseMissingAtTheEndAndTriesOnceMoreWhenItChanged() => Run(async page =>
    {
        page.Server.CollectionChannels["3"] = ["live-2", "live-9"];
        await page.OpenAllAsync();
        foreach (var id in new[] { "live-3", "live-2" }) page.Controller.ChooseRow(page.Shown(id), true, false);
        page.Controller.AskCollect();
        Assert.False(page.Controller.CanSubmitCollect);
        page.Controller.PickCollection("3");
        var refused = 0;
        page.Server.Intercept = (op, _) => op.StartsWith("PUT ") && refused++ == 0 ? AdminTvServer.Problem(412, "precondition_failed", "It changed.") : null;
        await page.Controller.SubmitCollectAsync();
        Assert.Equal(["live-2", "live-9", "live-3"], page.Server.CollectionChannels["3"]);
        Assert.Equal(2, page.Server.IfMatch.Count);
        Assert.Null(page.Controller.Collecting);
        Assert.Equal("1 channel added to Kids", page.Toasts.Single().Message);
        Assert.Equal(0, page.Controller.ChosenCount);
    });

    [Fact]
    public void ACollectionMadeInTheDialogIsNotMadeTwice() => Run(async page =>
    {
        page.Server.Collections = [];
        await page.OpenAllAsync();
        page.Controller.ChooseRow(page.Shown("live-3"), true, false);
        page.Controller.AskCollect();
        // With none to choose from, a new one is all there is to ask for.
        Assert.True(page.Controller is { HasNoneToChoose: true, IsCreatingCollection: true });
        await page.Controller.SubmitCollectAsync();
        Assert.Equal("Enter a name.", page.Controller.Collecting!.NameError);
        page.Controller.SetNewCollectionName(" Mornings ");
        page.Controller.SetNewCollectionVisibility(false);
        page.Server.Intercept = (op, _) => op.StartsWith("PUT ") ? AdminTvServer.Problem(500, "internal_error", "It broke.") : null;
        await page.Controller.SubmitCollectAsync();
        Same("""{"name":"Mornings","default_visible":false}""", page.WritesOf("/collections").Single().Body);
        Assert.Equal(("It broke.", "77", false), (page.Controller.Collecting!.Error, page.Controller.Collecting.CollectionId, page.Controller.IsCreatingCollection));
        page.Server.Intercept = (_, _) => null;
        await page.Controller.SubmitCollectAsync();
        Assert.Single(page.WritesOf("/collections"));
        Assert.Equal(["live-3"], page.Server.CollectionChannels["77"]);
        Assert.Null(page.Controller.Collecting);
    });
}
