using System.Globalization;
using SiloPlayer.Core.Services.Admin;
using Server = SiloPlayer.Tests.AdminTvCollectionServer;

namespace SiloPlayer.Tests;

/// <summary>"Add channels or groups" of a collection, and making a new one (official collectionPaging.test.tsx, collectionLinks.test.tsx).</summary>
public sealed class AdminTvCollectionAddTests
{
    private static Task Until(Func<bool> condition, string what) => AdminTvCollectionBench.UntilAsync(condition, what);
    private static string Own(AdminTvCollectionBench bench) => string.Join(' ', bench.Page.Contents.ChannelIds);

    private static async Task<AdminTvCollectionAdd> OpenAsync(AdminTvCollectionBench bench)
    {
        await bench.OpenAsync();
        bench.Page.OpenAdd();
        var add = bench.Page.Add!;
        await Until(() => add.Channels.Settled && bench.Page.CollectionsRead.Answered, "the channels to add");
        return add;
    }

    // --- Channels -----------------------------------------------------------------------------

    [Fact]
    public void ChannelsAreTickedAcrossSearchesAndJoinAtTheEnd() => AdminTvCollectionBench.Run(Server.WithOwn(2, 100), async bench =>
    {
        var add = await OpenAsync(bench);
        var channels = add.Channels;
        Assert.Equal("Add to Kids", add.Title);
        Assert.Equal(("Add channels (102 found)", 50, 3L), (channels.Title, channels.Rows!.Count, channels.PageCount));
        Assert.Equal((AdminTvCollectionChannelState.Held, true, "In this collection"), (channels.Rows[0].State, channels.Rows[0].IsTicked, channels.Rows[0].Badge));
        channels.Tick("c1", false);
        channels.Tick("c10", true);
        channels.NextPage();
        await Until(() => channels.Settled, "the second page");
        channels.Tick("c60", true);
        channels.SetTyped("Harbour 007");
        Assert.False(channels.Settled);
        Assert.False(channels.CanAddAll);
        bench.Time.Advance(TimeSpan.FromMilliseconds(300));
        await Until(() => channels.Settled, "the search");
        Assert.Equal(1, channels.PageNumber);
        channels.Tick("c7", true);
        Assert.Equal("Add selected (3)", channels.AddSelectedLabel);
        channels.AddSelected();
        Assert.Equal("c1 c2 c10 c60 c7", Own(bench));
        Assert.Equal("3 channels added", add.Added);
        Assert.False(channels.CanAddSelected);
        bench.Page.CloseAdd();
        Assert.Null(bench.Page.Add);
        Assert.Equal(AdminTvCollectionFocus.Contents, bench.Focused.Last());
        // They are named at once: the dialog read them.
        Assert.Equal(["Harbour 001", "Harbour 002", "Harbour 010", "Harbour 060", "Harbour 007"], bench.Page.Own.Rows.Select(row => row.Name));
    });

    [Fact]
    public void EveryMatchIsAddedButWhatASyncedGroupAlreadyGives() => AdminTvCollectionBench.Run(Server.WithGroup(), async bench =>
    {
        bench.Server.The.LeftOut = ["2"];
        var add = await OpenAsync(bench);
        Assert.Equal([AdminTvCollectionChannelState.Synced, AdminTvCollectionChannelState.On], add.Channels.Rows!.Take(2).Select(row => row.State));
        Assert.Equal("Add all matching (5)", add.Channels.AddAllLabel);
        await add.Channels.AddAllAsync();
        // "2" is left out of the group, so it is not in the collection through it.
        Assert.Equal("2 7 8 9", Own(bench));
        Assert.Equal("4 channels added", add.Added);
        Assert.Equal(new string?[] { null, "News" }, bench.Server.Of(Server.Ids).Select(asked => asked.One("source_group")));
        Assert.Empty(bench.Page.Contents.LeftOut);
    });

    [Fact]
    public void OnlyEnabledListedChannelsAreSuppliedByAGroup() => AdminTvCollectionBench.Run(Server.WithGroup(), async bench =>
    {
        bench.Server.Lineup[0] = bench.Server.Lineup[0] with { Enabled = false };
        bench.Server.Lineup[1] = bench.Server.Lineup[1] with { Listed = false };
        var channels = (await OpenAsync(bench)).Channels;
        Assert.Equal([AdminTvCollectionChannelState.Off, AdminTvCollectionChannelState.On], channels.Rows!.Take(2).Select(row => row.State));
        channels.SetState(AdminTvChannelState.Off);
        await Until(() => channels.Settled, "disabled channels");
        await channels.AddAllAsync();
        Assert.Equal("1", Own(bench));
        channels.SetState(AdminTvChannelState.All);
        await Until(() => channels.Settled, "all channels");
        await channels.AddAllAsync();
        Assert.Equal("1 2 7 8 9", Own(bench));
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DoneWaitsForBulkAdditions(bool group) => AdminTvCollectionBench.Run(Server.WithGroup(), async bench =>
    {
        bench.Server.The.Groups.Clear();
        var add = await OpenAsync(bench);
        await Until(() => add.Groups.Rows != null, "the source groups");
        add.Groups.Tick(add.Groups.Rows![0].Offer, true);
        add.Groups.SetKeepsInSync(false);
        var gate = new TaskCompletionSource();
        bench.Server.Hold = asked => asked.Op == Server.Ids ? gate.Task : null;
        var adding = group ? add.Groups.AddAsync() : add.Channels.AddAllAsync();
        Assert.True(add.IsAdding);
        bench.Page.CloseAdd();
        Assert.Same(add, bench.Page.Add);
        gate.SetResult();
        await adding;
        bench.Page.CloseAdd();
        Assert.Null(bench.Page.Add);
        Assert.Equal(group ? "1 2" : "1 2 7 8 9", Own(bench));
    });

    [Fact]
    public void AnAnswerOfIdsIsDroppedOnceAnotherSearchIsTyped() => AdminTvCollectionBench.Run(Server.WithOwn(1, 5), async bench =>
    {
        var add = await OpenAsync(bench);
        var gate = new TaskCompletionSource();
        bench.Server.Hold = asked => asked.Op == Server.Ids ? gate.Task : null;
        var adding = add.Channels.AddAllAsync();
        Assert.True(add.Channels.IsAdding);
        add.Channels.SetTyped("x");
        Assert.False(add.Channels.IsAdding);
        gate.SetResult();
        await adding;
        Assert.Equal("c1", Own(bench));
        Assert.Equal("", add.Added);
    });

    [Fact]
    public void IdsThatComeLateJoinTheListAsItIsThenAndKeepTheTicksMadeSince() => AdminTvCollectionBench.Run(Server.WithOwn(1, 5), async bench =>
    {
        var add = await OpenAsync(bench);
        var gate = new TaskCompletionSource();
        bench.Server.Hold = asked => asked.Op == Server.Ids ? gate.Task : null;
        bench.Server.Intercept = asked => asked.Op == Server.Ids ? AdminTvServer.Json(new() { ["ids"] = AdminTvRow.Strings(["c1", "c2", "c3"]), ["matching"] = 3 }) : null;
        var adding = add.Channels.AddAllAsync();
        add.Channels.Tick("c3", true);
        add.Channels.AddSelected();
        add.Channels.Tick("c5", true);
        gate.SetResult();
        await adding;
        Assert.Equal("c1 c3 c2", Own(bench));
        Assert.Equal("1 channel added", add.Added);
        Assert.Equal("Add selected (1)", add.Channels.AddSelectedLabel);
    });

    [Fact]
    public void ASearchTheServerCutsShortAddsNothingAndSaysSo() => AdminTvCollectionBench.Run(Server.WithOwn(1, 5), async bench =>
    {
        var add = await OpenAsync(bench);
        bench.Server.Intercept = asked => asked.Op == Server.Ids ? AdminTvServer.Json(new() { ["ids"] = AdminTvRow.Strings(["c2"]), ["matching"] = 12_000 }) : null;
        await add.Channels.AddAllAsync();
        Assert.Equal("Found 12,000 channels, which exceeds the 10,000-channel bulk limit. Narrow your filter and try again.", add.Channels.AddAllError);
        Assert.Equal("c1", Own(bench));
        // It was about that search.
        add.Channels.SetState(AdminTvChannelState.Off);
        Assert.Null(add.Channels.AddAllError);
    });

    [Fact]
    public void MoreThanItCanHoldIsRefusedWithTheTicksKept() => AdminTvCollectionBench.Run(Server.WithOwn(0, 3), async bench =>
    {
        bench.Server.The.Channels = [.. Enumerable.Range(0, 9_999).Select(index => $"x{index}")];
        var add = await OpenAsync(bench);
        add.Channels.Tick("c1", true);
        Assert.Null(add.Channels.Limit);
        add.Channels.Tick("c2", true);
        Assert.Equal("Collections can hold up to 10,000 channels. Remove some channels or select fewer.", add.Channels.Limit);
        Assert.False(add.Channels.CanAddSelected);
        await add.Channels.AddAllAsync();
        Assert.True(bench.Page.Overflow);
        Assert.Equal(("", 9_999), (add.Added, bench.Page.Contents.ChannelIds.Count));
        add.Channels.Tick("c2", false);
        add.Channels.AddSelected();
        Assert.Equal((false, 10_000, "1 channel added"), (bench.Page.Overflow, bench.Page.Contents.ChannelIds.Count, add.Added));
    });

    [Fact]
    public void TheListIsNarrowedOnTheServerFromItsFirstPage() => AdminTvCollectionBench.Run(Server.WithOwn(1, 100), async bench =>
    {
        var channels = (await OpenAsync(bench)).Channels;
        channels.NextPage();
        await Until(() => channels.Settled, "the second page");
        Assert.False(channels.IsLimited);
        channels.SetMostly("news");
        Assert.Equal("Mostly News", AdminTvCollectionChannelPicker.KindText("news"));
        channels.SetState(AdminTvChannelState.Off);
        channels.SetCollection(AdminTvChannelCollection.None);
        channels.SetOrigin(AdminTvChannelOrigin.Virtual);
        Assert.True(channels.IsLimited);
        Assert.Null(channels.Groups);
        await Until(() => channels.Settled, "the narrowed list");
        var asked = bench.Server.Of(Server.Channels).Last();
        Assert.Equal(("news", "false", "true", "scheduled", "number", null), (asked.One("mostly"), asked.One("enabled"), asked.One("uncollected"), asked.One("kind"), asked.One("sort"), asked.One("cursor")));
        Assert.Equal(1, channels.PageNumber);
        channels.SetOrigin(AdminTvChannelOrigin.Source("src-1"));
        Assert.NotNull(channels.Groups);
    });

    [Fact]
    public void AFailedReadOffersNothingAndStartsAgainFromTheFirstPage() => AdminTvCollectionBench.Run(Server.WithOwn(1, 100), async bench =>
    {
        var channels = (await OpenAsync(bench)).Channels;
        bench.Server.Intercept = asked => asked.One("cursor") != null ? AdminTvServer.Problem(400, "invalid_cursor", "Old cursor.") : null;
        channels.NextPage();
        await Until(() => channels.Failed != null, "the failure");
        Assert.True(channels is { Rows: null, HasPager: false, CanAddAll: false, Matching: 0 });
        bench.Server.Intercept = _ => null;
        var reads = bench.Server.Of(Server.Channels).Count();
        channels.Retry();
        await Until(() => channels.Settled, "the list again");
        Assert.Equal((1, 50, reads + 1), (channels.PageNumber, channels.Rows!.Count, bench.Server.Of(Server.Channels).Count()));
    });

    // --- Source groups --------------------------------------------------------------------------

    [Fact]
    public void AGroupIsKeptInSyncOrAddedOnce() => AdminTvCollectionBench.Run(Server.WithOwn(0), async bench =>
    {
        bench.Server.Lineup.AddRange([new("7", "Toons", "1", "src-1", "Cartoons"), new("8", "Off", "2", "src-1", "Cartoons", Enabled: false), new("9", "Wire", "3", "src-1", "News"), new("10", "Desk", "4", "src-1", "News")]);
        bench.Server.The.Profiles = [("5", "p2")];
        var add = await OpenAsync(bench);
        Assert.True(add.HasGroups);
        var groups = add.Groups;
        await Until(() => groups.Rows != null, "the groups");
        Assert.Equal(["1 channel on", "2 channels on"], groups.Rows!.Select(row => row.Fact));
        groups.Tick(groups.Rows![0].Offer, true);
        Assert.Equal("1 child profile can see this collection, so it gets new channels from these groups too.", groups.Warning);
        await groups.AddAsync();
        Assert.Equal("1 group added", add.Added);
        Assert.Equal((true, true, "Already synced"), (groups.Rows[0].IsHeld, groups.Rows[0].IsTicked, groups.Rows[0].Fact));
        Assert.Equal(1, bench.Page.Groups[0].Group.ChannelCount);

        groups.Tick(groups.Rows![1].Offer, true);
        groups.SetKeepsInSync(false);
        Assert.Null(groups.Warning);
        Assert.Equal("Adds today\u2019s 2 channels, and nothing after that.", groups.OnceHint);
        await groups.AddAsync();
        Assert.Equal("2 channels added", add.Added);
        Assert.Equal("9 10", Own(bench));
        Assert.False(groups.CanAdd);
        bench.Page.CloseAdd();
        await bench.SettleAsync();
        await bench.SaveAsync();
        Assert.Equal([("src-1", "Cartoons", "following")], bench.Server.The.Groups);
        Assert.Equal(["9", "10"], bench.Server.The.Channels);
    });

    [Fact]
    public void AGroupTooLargeToAddOnceStaysTicked() => AdminTvCollectionBench.Run(Server.WithGroup(), async bench =>
    {
        bench.Server.The.Groups = [];
        bench.Server.The.Channels = ["9"];
        var add = await OpenAsync(bench);
        await Until(() => add.Groups.Rows != null, "the groups");
        add.Groups.Tick(add.Groups.Rows![0].Offer, true);
        add.Groups.SetKeepsInSync(false);
        bench.Server.Intercept = asked => asked.Op == Server.Ids ? AdminTvServer.Json(new() { ["ids"] = AdminTvRow.Strings(["1"]), ["matching"] = 10_001 }) : null;
        await add.Groups.AddAsync();
        Assert.Equal("News has 10,001 channels, too many to add at once. Keep it in sync instead.", add.Groups.Error);
        bench.Server.Intercept = asked => asked.Op == Server.Ids
            ? AdminTvServer.Json(new() { ["ids"] = AdminTvRow.Strings(Enumerable.Range(0, 10_000).Select(index => $"n{index}")), ["matching"] = 10_000 }) : null;
        await add.Groups.AddAsync();
        Assert.Contains("10,000", add.Groups.Error);
        Assert.True(add.Groups.CanAdd);
        Assert.Equal("9", Own(bench));
    });

    [Fact]
    public void SyncWaitsForTheChildWarning() => AdminTvCollectionBench.Run(Server.WithGroup(), async bench =>
    {
        bench.Server.The.Groups.Clear();
        bench.Server.The.Profiles.Add(("5", "p2"));
        var gate = new TaskCompletionSource();
        bench.Server.Hold = asked => asked.Op == Server.GetProfiles ? gate.Task : null;
        bench.Page.Open("3");
        await Until(() => bench.Page.CanEdit, "the collection");
        bench.Page.OpenAdd();
        var groups = bench.Page.Add!.Groups;
        await Until(() => groups.Rows != null, "the groups");
        groups.Tick(groups.Rows![0].Offer, true);
        Assert.False(groups.CanAdd);
        await groups.AddAsync();
        Assert.Empty(bench.Page.Groups);
        groups.SetKeepsInSync(false);
        Assert.True(groups.CanAdd);
        groups.SetKeepsInSync(true);
        gate.SetResult();
        await Until(() => groups.CanAdd, "profile permissions");
        Assert.Contains("1 child profile", groups.Warning);
    });

    [Fact]
    public void GrantsThatCouldNotBeReadAreAWarningToo() => AdminTvCollectionBench.Run(Server.WithOwn(1), async bench =>
    {
        bench.Server.The.Profiles = [("5", "p2")];
        bench.Server.Intercept = asked => asked.Op == Server.GetProfiles ? AdminTvServer.Problem(500, "internal_error", "No.") : null;
        var add = await OpenAsync(bench);
        Assert.True(bench.Page.GrantsFailed);
        Assert.Equal("Could not load profile permissions.", add.Groups.Warning);
    });

    [Fact]
    public void AServerWithoutLiveChannelsLeavesOnlyChannelsPickedByHand() => AdminTvCollectionBench.Run(Server.WithOwn(1, 2), async bench =>
    {
        bench.Server.HasLivePart = false;
        var add = await OpenAsync(bench);
        Assert.False(add.HasGroups);
        Assert.Null(add.Channels.Groups);
        add.Channels.Tick("c2", true);
        add.Channels.AddSelected();
        Assert.Equal("c1 c2", Own(bench));
        bench.Page.Suspend();
        bench.List.Open();
        await Until(() => bench.List.Rows != null && bench.List.SourcesRead.Answered, "the list");
        bench.List.StartCreating();
        Assert.False(bench.List.Creating!.OffersGroup);
        bench.List.Creating.ChooseGroup();
        Assert.Equal(AdminTvNewCollectionStep.Choose, bench.List.Creating.Step);
    });

    // --- The list, and a new collection --------------------------------------------------------------

    private const string OrderUrl = "/api/v2/admin/tv/collection-order";

    private static HttpResponseMessage OrderResponse()
    {
        var response = AdminMonitorKit.Json("""{"collection_ids":["3","4"]}""");
        response.Headers.ETag = new("\"order\"");
        return response;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PickupSurvivesRefreshAndOrderIsGuarded(bool conflict) => AdminTvCollectionBench.Run(Server.WithGroup(), async bench =>
    {
        bench.Server.Collections.Add(new() { Id = "4", Name = "Desk" });
        var list = bench.List;
        list.Toast += toast => bench.Toasts.Add(toast.Message);
        list.Open();
        await Until(() => list.Rows?.Count == 2, "list before move");
        var shown = list.Rows!;
        Assert.True(list.BeginMove(shown));
        await list.RetryAsync();
        Assert.Same(shown, list.Rows);
        bench.Server.Intercept = asked => asked.Op switch
        {
            "GET " + OrderUrl => OrderResponse(),
            "PUT " + OrderUrl => conflict ? AdminTvServer.Problem(412, "precondition_failed", "Order changed")
                : AdminMonitorKit.Json("""{"collection_ids":["4","3"]}"""),
            "GET /api/v2/admin/tv/collections" when !conflict => AdminTvServer.Problem(500, "internal_error", "Read failed"),
            _ => null,
        };
        await list.MoveAsync(shown, 0, 1);
        Assert.False(list.SavingOrder || list.WritingOrder || list.HoldsNews);
        Assert.Single(bench.Server.Of("PUT " + OrderUrl));
        Assert.Equal(conflict ? "3" : "4", list.Rows![0].Id);
        Assert.Equal(!conflict, list.Failed);
        if (conflict) Assert.Contains("The collection list changed. Review the latest order and try again.", bench.Toasts);
    });

    [Fact]
    public void OrderConflictIsReportedBeforeLeavingDuringReload() => AdminTvCollectionBench.Run(Server.WithGroup(), async bench =>
    {
        bench.Server.Collections.Add(new() { Id = "4", Name = "Desk" });
        var list = bench.List;
        list.Toast += toast => bench.Toasts.Add(toast.Message);
        list.Open();
        await Until(() => list.Rows?.Count == 2, "list before move");
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bench.Server.Hold = asked => asked.Op == "GET " + Server.Tv + "/collections" ? hold.Task : null;
        bench.Server.Intercept = asked => asked.Op == "GET " + OrderUrl
            ? AdminMonitorKit.Json("""{"collection_ids":["3","4","5"]}""") : null;
        var moving = list.MoveAsync(list.Rows!, 0, 1);
        await Until(() => bench.Server.Of("GET " + Server.Tv + "/collections").Count() == 2, "conflict reload");
        Assert.True(list.SavingOrder && !list.WritingOrder);
        Assert.Contains("The collection list changed. Review the latest order and try again.", bench.Toasts);
        Assert.Empty(bench.Server.Writes);
        list.Suspend();
        hold.TrySetResult();
        await moving;
    });

    [Fact]
    public void SwitchingProfileDuringOrderReadPreventsTheWrite() => AdminTvCollectionBench.Run(Server.WithGroup(), async bench =>
    {
        bench.Server.Collections.Add(new() { Id = "4", Name = "Desk" });
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bench.Server.Hold = asked => asked.Op == "GET " + OrderUrl ? hold.Task : null;
        bench.Server.Intercept = asked => asked.Op == "GET " + OrderUrl ? OrderResponse() : null;
        var list = bench.List;
        list.Open();
        await Until(() => list.Rows?.Count == 2, "list before move");
        var moving = list.MoveAsync(list.Rows!, 0, 1);
        await Until(() => bench.Server.Of("GET " + OrderUrl).Any(), "order check");
        bench.Kit.Auth.SelectProfile("p2", null, new SiloPlayer.Core.Models.Auth.Profile { Id = "p2", Name = "Other" });
        hold.TrySetResult();
        await moving;
        Assert.Empty(bench.Server.Writes);
        Assert.Null(list.Rows);
    });

    [Fact]
    public void TheListSaysWhatEachCollectionIs() => AdminTvCollectionBench.Run(Server.WithGroup(), async bench =>
    {
        bench.Server.The.Profiles = [("5", "p2")];
        bench.Server.Collections.Add(new() { Id = "4", Name = "Desk", Order = "name", Visible = false, Channels = ["7"] });
        bench.Server.Collections.Add(new() { Id = "5", Name = "Old", Order = "number", Groups = [("src-1", "News", "following"), ("src-1", "Gone", "group_missing")] });
        bench.Server.Collections.Add(new() { Id = "6", Name = "Both", Groups = [("src-1", "News", "following"), ("src-1", "More", "following")] });
        bench.List.Open();
        Assert.True(bench.List.IsLoading);
        await Until(() => bench.List.Rows != null, "the list");
        var rows = bench.List.Rows!;
        Assert.Equal(new AdminTvCollectionListRow("3", "Newsroom", true, "Synced from News", false, "2 channels", "Show by default", "1 profile granted", "Manual order"), rows[0]);
        Assert.Equal(new AdminTvCollectionListRow("4", "Desk", false, null, false, "1 channel", "Granted profiles only", "0 profiles granted", "By name"), rows[1]);
        Assert.Equal(("Group missing", true), (rows[2].Sync, rows[2].SyncIsMissing));
        Assert.Equal("2 synced groups", rows[3].Sync);
        Assert.Equal("/admin/live/collections/3", rows[0].Href);
        Assert.Same(rows, bench.List.Rows);
    });

    [Fact]
    public void AnOpenListKeepsItsRowsAndRenderedOptionsAreCheckedByIdentity() => AdminTvCollectionBench.Run(Server.WithGroup(), async bench =>
    {
        bench.Server.Lineup.Add(new("6", "Match", "6", "src-1", "Sports"));
        bench.List.Open();
        await Until(() => bench.List.Rows != null && bench.List.Sources != null, "the list");
        var rows = bench.List.Rows;
        bench.List.StartCreating();
        var creating = bench.List.Creating!;
        creating.ChooseGroup();
        var source = Assert.Single(creating.SourceOptions);
        bench.Time.Advance(TimeSpan.FromMinutes(6));
        Assert.True(creating.PickSource(source));
        Assert.Same(rows, bench.List.Rows);
        await Until(() => creating.Groups.Rows?.Count == 2, "both groups");
        var news = creating.Groups.Rows![0];
        creating.Groups.SetTyped("Sports");
        bench.Time.Advance(TimeSpan.FromMilliseconds(250));
        await Until(() => creating.Groups.Rows?.Count == 1, "the narrowed list");
        Assert.False(creating.PickGroup(news));
        Assert.Null(creating.Group);
        creating.SetSourceTyped("another source");
        Assert.False(creating.PickSource(source));
    });

    [Fact]
    public void ReturningFromChannelsRevalidatesEvenAFreshList() => AdminTvCollectionBench.Run(Server.WithOwn(1), async bench =>
    {
        bench.List.Open();
        await Until(() => bench.List.Rows != null, "the list");
        bench.List.Suspend();
        bench.Server.Collections.Add(new() { Id = "4", Name = "From Channels" });
        bench.List.Open();
        Assert.False(bench.List.IsLoading);
        await Until(() => bench.List.Rows?.Count == 2, "the collection created on Channels");
        Assert.Equal("From Channels", bench.List.Rows![1].Name);
    });

    [Fact]
    public void AListThatCannotBeReadIsReadOnRetry() => AdminTvCollectionBench.Run(Server.WithOwn(1), async bench =>
    {
        bench.Server.Intercept = asked => asked.Op.EndsWith("/collections", StringComparison.Ordinal) ? AdminTvServer.Problem(500, "internal_error", "No.") : null;
        bench.List.Open();
        await Until(() => bench.List.Failed, "the failure");
        bench.Server.Intercept = _ => null;
        await bench.List.RetryAsync();
        Assert.Equal((false, 1), (bench.List.Failed, bench.List.Rows!.Count));
    });

    [Fact]
    public void TheListIsKeptBetweenPagesAndShowsWhatWasSaved() => AdminTvCollectionBench.Run(Server.WithOwn(1), async bench =>
    {
        bench.List.Open();
        await Until(() => bench.List.Rows != null, "the list");
        bench.List.Suspend();
        await bench.OpenAsync();
        bench.Page.SetName("Desk");
        await bench.SaveAsync();
        bench.Page.Suspend();
        bench.List.Open();
        // Without a placeholder, and already with the new name.
        Assert.Equal((false, "Desk"), (bench.List.IsLoading, bench.List.Rows![0].Name));
        // The page of it has its name before it is read.
        Assert.Equal(("Desk", null), (bench.Store.Known("3")?.Name, bench.Store.Known("4")));
        var kept = bench.Server.Of("GET /api/v2/admin/tv/collections").Count();
        await Until(() => bench.Server.Of("GET /api/v2/admin/tv/collections").Count() > 1, "the list again");
        Assert.InRange(kept, 1, 2);
        // Older than five minutes it is nobody's any more.
        bench.List.Suspend();
        bench.Time.Advance(TimeSpan.FromMinutes(6));
        Assert.Null(bench.List.Rows);
        Assert.Null(bench.Store.Known("3"));
    });

    [Fact]
    public void ANewCollectionIsAskedForItsNameAndWhoSeesIt() => AdminTvCollectionBench.Run(Server.WithOwn(1), async bench =>
    {
        var created = new List<string>();
        bench.List.Created += created.Add;
        bench.List.Open();
        await Until(() => bench.List.Rows != null && bench.List.Sources != null, "the list");
        bench.List.StartCreating();
        var creating = bench.List.Creating!;
        Assert.Equal(("New collection", null, true), (creating.Title, creating.Description, creating.OffersGroup!.Value));
        creating.ChooseManual();
        var asked = 0;
        creating.NameAsked += () => asked++;
        await creating.SubmitAsync();
        Assert.Equal(("Enter a name.", 1), (creating.Error, asked));
        creating.SetName(" Desk ");
        creating.SetEveryone(false);
        Assert.Equal("", creating.Error);
        bench.Server.Intercept = asked => asked.Op.StartsWith("POST", StringComparison.Ordinal) ? AdminTvServer.Problem(409, "conflict", "Full.") : null;
        await creating.SubmitAsync();
        Assert.Equal("Collection limit reached (200). Delete a collection to add another.", creating.Error);
        bench.Server.Intercept = _ => null;
        var submit = creating.SubmitAsync();
        Assert.True(creating.IsWorking);
        // It stays while the collection is being made, and a second press does nothing.
        bench.List.CloseCreating();
        Assert.NotNull(bench.List.Creating);
        await Task.WhenAll(submit, creating.SubmitAsync());
        Assert.Equal(["77"], created);
        Assert.Null(bench.List.Creating);
        Assert.Equal(2, bench.Server.Writes.Count);
        Assert.Equal("""{"name":"Desk","default_visible":false}""", bench.Server.Of("POST /api/v2/admin/tv/collections").Last().Body!.ToJsonString());
        Assert.Contains(bench.List.Rows!, row => row.Id == "77");
    });

    [Fact]
    public void ACollectionIsMadeOfAGroup() => AdminTvCollectionBench.Run(Server.WithGroup(), async bench =>
    {
        for (var index = 2; index <= 60; index++) bench.Server.Sources.Add(($"src-{index}", $"Playlist {index.ToString(CultureInfo.InvariantCulture)}"));
        bench.List.Open();
        await Until(() => bench.List.Sources != null, "the sources");
        bench.List.StartCreating();
        var creating = bench.List.Creating!;
        creating.ChooseGroup();
        Assert.Equal("Choose a source group", creating.Title);
        Assert.Equal((50, true), (creating.SourceOptions.Count, creating.HasMoreSources));
        creating.ShowMoreSources();
        Assert.Equal((60, false), (creating.SourceOptions.Count, creating.HasMoreSources));
        creating.SetSourceTyped("list a");
        creating.PickSource(Assert.Single(creating.SourceOptions));
        await Until(() => creating.Groups.Rows != null, "the groups");
        creating.ContinueWithGroup();
        Assert.Equal(AdminTvNewCollectionStep.PickGroup, creating.Step);
        creating.Groups.SetTyped("nothing");
        bench.Time.Advance(TimeSpan.FromMilliseconds(250));
        await Until(() => creating.Groups.IsEmpty, "no group");
        creating.Groups.SetTyped("");
        bench.Time.Advance(TimeSpan.FromMilliseconds(250));
        await Until(() => creating.Groups.Rows is { Count: 1 }, "the group again");
        creating.PickGroup(creating.Groups.Rows![0]);
        creating.ContinueWithGroup();
        Assert.Equal(("Create collection from News", "News", true), (creating.Title, creating.Name, creating.KeepsInSync));
        await creating.SubmitAsync();
        Assert.Equal("""{"name":"News","channel_order":"manual","follows":{"source_id":"src-1","group":"News"}}""", bench.Server.Of("POST /api/v2/admin/tv/collections").Single().Body!.ToJsonString());
    });
}
