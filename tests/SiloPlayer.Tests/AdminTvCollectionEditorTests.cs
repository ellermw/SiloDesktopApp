using System.Text.Json.Nodes;
using SiloPlayer.Core.Models.Admin;
using SiloPlayer.Core.Services.Admin;
using Server = SiloPlayer.Tests.AdminTvCollectionServer;

namespace SiloPlayer.Tests;

/// <summary>What a collection holds and who sees it, before anything is saved (official collectionLinks.test.tsx, collectionPaging.test.tsx).</summary>
public sealed class AdminTvCollectionEditorTests
{
    private static readonly AdminTvCollectionGroupKey News = new("src-1", "News");
    private static Task Until(Func<bool> condition, string what) => AdminTvCollectionBench.UntilAsync(condition, what);
    private static IEnumerable<AdminTvAsked> RowReads(AdminTvCollectionBench bench) => bench.Server.Of(Server.Channels).Where(asked => asked.One("ids") != null && asked.One("listed") == null);
    private static string Own(AdminTvCollectionBench bench) => string.Join(' ', bench.Page.Contents.ChannelIds);

    // --- Opening ------------------------------------------------------------------------

    [Fact]
    public void ACollectionThatIsGoneOrCannotBeReadIsSaid() => AdminTvCollectionBench.Run(Server.WithOwn(1), async bench =>
    {
        bench.Page.Open("99");
        await Until(() => bench.Page.State == AdminTvCollectionState.NotFound, "not found");
        bench.Server.Intercept = asked => asked.Op == Server.Get ? AdminTvServer.Problem(500, "internal_error", "No.") : null;
        bench.Page.Open("3");
        await Until(() => bench.Page.State == AdminTvCollectionState.Failed, "failed");
        Assert.NotEqual("", bench.Page.LoadError);
        bench.Server.Intercept = _ => null;
        await bench.Page.RetryLoadAsync();
        await bench.SettleAsync();
        Assert.Equal("c1", Own(bench));
    });

    [Fact]
    public void LeavingEndsEverythingThatWasRead() => AdminTvCollectionBench.Run(Server.WithOwn(2), async bench =>
    {
        await bench.OpenAsync();
        bench.Page.RemoveChannel("c1");
        bench.Page.OpenAdd();
        bench.Page.OpenReach();
        bench.Page.OpenPermissions();
        bench.Page.Suspend();
        Assert.True(bench.Page is { Record: null, Add: null, Reach: null, IsDirty: false, State: AdminTvCollectionState.Loading });
        await AdminTvPage.RestAsync();
        Assert.Null(bench.Page.Record);
    });

    // --- Its own channels, a page at a time ------------------------------------------------

    [Fact]
    public void OnlyThePageShownIsReadAndAMoveWithinItReadsNothing() => AdminTvCollectionBench.Run(Server.WithOwn(120), async bench =>
    {
        await bench.OpenAsync();
        Assert.Equal(50, Assert.Single(RowReads(bench)).Query["ids"].Length);
        Assert.Equal(("Harbour 001", "1"), (bench.Page.Own.Rows[0].Name, bench.Page.Own.Rows[0].Number));
        Assert.Equal((3, true), (bench.Page.Own.Pages, bench.Page.Own.HasPager));
        bench.Page.MoveChannel(0, 5);
        Assert.Equal("Harbour 001 moved to position 6 of 120", bench.Said.Last());
        await bench.SettleAsync();
        Assert.Single(RowReads(bench));
        // Taken away, one channel of the next page comes into view: only that one is read.
        bench.Page.RemoveChannel("c1");
        Assert.Equal("Harbour 001 removed", bench.Said.Last());
        Assert.Equal("Loading channel\u2026", bench.Page.Own.Rows[49].Name);
        await bench.SettleAsync();
        Assert.Equal(["c51"], RowReads(bench).Last().Query["ids"]);
        Assert.Equal("Harbour 051", bench.Page.Own.Rows[49].Name);
    });

    [Fact]
    public void AMoveOverTheEdgeOfAPageFollowsTheChannel() => AdminTvCollectionBench.Run(Server.WithOwn(60), async bench =>
    {
        await bench.OpenAsync();
        bench.Page.MoveChannel(49, 50);
        Assert.Equal(1, bench.Page.Own.Page);
        Assert.Equal("Harbour 050", bench.Page.Own.Rows[0].Name);
        await bench.SettleAsync();
        bench.Page.MoveChannel(50, 49);
        Assert.Equal(0, bench.Page.Own.Page);
        // A drop stays on the page it was made on.
        bench.Page.MoveChannel(0, 3, turns: false);
        Assert.Equal(0, bench.Page.Own.Page);
        Assert.StartsWith("c2 c3 c4 c1 c5", Own(bench));
    });

    [Fact]
    public void AListThatShrinksUnderALaterPageAndGrowsAgainStaysOnThePageShown() => AdminTvCollectionBench.Run(Server.WithOwn(51), async bench =>
    {
        await bench.OpenAsync();
        bench.Page.Own.Next();
        await bench.SettleAsync();
        Assert.Equal("c51", Assert.Single(bench.Page.Own.Rows).Id);
        bench.Page.RemoveChannel("c51");
        Assert.Equal((0, 1), (bench.Page.Own.Page, bench.Page.Own.Pages));
        bench.Page.Edit(now => now.WithOwn(["c51"]));
        Assert.Equal((0, 2), (bench.Page.Own.Page, bench.Page.Own.Pages));
    });

    [Fact]
    public void ADeletedChannelIsFoundWhenItsPageIsReadAndBlocksTheSaveUntilItIsRemoved() => AdminTvCollectionBench.Run(Server.WithOwn(60), async bench =>
    {
        bench.Server.Lineup.RemoveAll(channel => channel.Id == "c55");
        await bench.OpenAsync();
        bench.Page.SetName("Desk");
        Assert.True(bench.Page.CanSave);
        Assert.Null(bench.Page.MissingNotice);
        bench.Page.Own.Next();
        await bench.SettleAsync();
        var row = bench.Page.Own.Rows[4];
        Assert.Equal((true, "Deleted channel c55"), (row.IsMissing, row.Name));
        Assert.Equal("1 channel was deleted. Remove it before saving.", bench.Page.MissingNotice);
        Assert.Equal("Remove deleted channels before saving.", bench.Page.SaveMessage);
        Assert.False(bench.Page.CanSave);
        bench.Page.RemoveMissing();
        Assert.Null(bench.Page.MissingNotice);
        await bench.SettleAsync();
        await bench.SaveAsync();
        Assert.DoesNotContain("c55", bench.Server.The.Channels);
    });

    [Fact]
    public void APageThatCouldNotBeReadIsFailedNotLoadingAndIsReadOnRetry() => AdminTvCollectionBench.Run(Server.WithOwn(60), async bench =>
    {
        await bench.OpenAsync();
        bench.Server.Intercept = asked => asked.Op == Server.Channels ? AdminTvServer.Problem(500, "internal_error", "No.") : null;
        bench.Page.Own.Next();
        await bench.SettleAsync();
        Assert.True(bench.Page.Own.Failed);
        Assert.NotNull(bench.Page.Own.Error);
        // Another edit does not ask for the same page again and again.
        var reads = RowReads(bench).Count();
        bench.Page.SetName("Desk");
        await AdminTvPage.RestAsync();
        Assert.Equal(reads, RowReads(bench).Count());
        bench.Server.Intercept = _ => null;
        await bench.Page.Own.RetryAsync();
        await bench.SettleAsync();
        Assert.Equal((false, null), (bench.Page.Own.Failed, bench.Page.Own.Error));
        Assert.Equal("Harbour 051", bench.Page.Own.Rows[0].Name);
    });

    // --- Its groups ----------------------------------------------------------------------------

    [Fact]
    public void AChannelOfAGroupIsLeftOutAndPutBack() => AdminTvCollectionBench.Run(Server.WithGroup(), async bench =>
    {
        await bench.OpenAsync();
        var group = Assert.Single(bench.Page.Groups);
        Assert.Equal(("News", "Playlist A", "2 channels"), (group.Name, group.Source, group.Facts));
        Assert.Equal("Show channels", group.ToggleLabel);
        group.Toggle();
        await Until(() => group.Channels != null, "the group's channels");
        Assert.Equal(["Alpha", "Bravo"], group.Channels!.Select(channel => channel.Name));
        group.LeaveOut("1", true);
        Assert.Same(group, bench.Page.Groups[0]);
        Assert.Equal("1 channel \u00B7 1 left out", group.Facts);
        Assert.True(group.Channels![0].IsLeftOut);
        Assert.Equal("1", bench.Page.LeftOutFacts);
        await bench.SettleAsync();
        var row = Assert.Single(bench.Page.LeftOut.Rows);
        Assert.Equal(("Alpha", "From News \u00B7 1"), (row.Name, row.From));
        await bench.SaveAsync();
        Assert.Equal(["1"], bench.Server.The.LeftOut);
        bench.Page.PutBack(bench.Page.LeftOut.Rows[0]);
        Assert.Empty(bench.Page.Contents.LeftOut);
        Assert.Equal("2 channels", group.Facts);
        // Its own as well: it stays whatever the group does.
        bench.Page.Edit(now => now.WithOwn(["2"]));
        Assert.True(group.Channels![1].IsOwn);
    });

    [Fact]
    public void GroupCountsFollowPromotionsAndRemovals() => AdminTvCollectionBench.Run(Server.WithGroup(), async bench =>
    {
        bench.Server.The.LeftOut = ["1"];
        await bench.OpenAsync();
        var group = bench.Page.Groups[0];
        bench.Page.OpenAdd();
        var channels = bench.Page.Add!.Channels;
        await Until(() => channels.Settled, "the channels");
        channels.Tick("1", true);
        channels.AddSelected();
        Assert.Empty(bench.Page.Contents.LeftOut);
        Assert.Equal((1L, 0L), (group.Group.ChannelCount, group.Group.LeftOutCount));
        channels.Tick("2", true);
        channels.AddSelected();
        Assert.Equal(0, group.Group.ChannelCount);
        bench.Page.CloseAdd();
        bench.Page.RemoveChannel("2");
        Assert.Equal(1, group.Group.ChannelCount);
        bench.Page.RemoveChannel("1");
        Assert.Equal(2, group.Group.ChannelCount);
    });

    [Fact]
    public void ANewGroupDoesNotCountAnOwnedChannel() => AdminTvCollectionBench.Run(Server.WithGroup(), async bench =>
    {
        bench.Server.The.Groups.Clear();
        bench.Server.The.Channels = ["1"];
        await bench.OpenAsync();
        bench.Page.OpenAdd();
        var groups = bench.Page.Add!.Groups;
        await Until(() => groups.Rows != null, "the group");
        groups.Tick(groups.Rows![0].Offer, true);
        await groups.AddAsync();
        Assert.Equal("1 channel", Assert.Single(bench.Page.Groups).Facts);
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ExclusionsAreResolvedEvenOutsideTheMembershipAnswer(bool keep) => AdminTvCollectionBench.Run(Server.WithGroup(), async bench =>
    {
        bench.Server.Lineup[0] = bench.Server.Lineup[0] with { Enabled = false };
        bench.Server.Lineup.Add(new("5", "Match", "5", "src-1", "Sports"));
        bench.Server.The.Groups.Add(("src-1", "Sports", "following"));
        bench.Server.The.LeftOut = ["1", "5"];
        await bench.OpenAsync();
        var group = bench.Page.Groups[0];
        if (keep) await group.StopSyncingAsync();
        else
        {
            bench.Server.Intercept = asked => asked.Op == Server.Ids ? AdminTvServer.Json(new() { ["ids"] = AdminTvRow.Strings(["2"]), ["matching"] = 10_001 }) : null;
            await group.RemoveAsync();
        }
        Assert.Equal(["5"], bench.Page.Contents.LeftOut);
        Assert.Equal(keep ? "2" : "", Own(bench));
    });

    [Fact]
    public void EndingASyncKeepsTodaysChannels() => AdminTvCollectionBench.Run(Server.WithGroup(), async bench =>
    {
        bench.Server.The.Channels = ["9"];
        bench.Server.The.LeftOut = ["1"];
        await bench.OpenAsync();
        await bench.Page.Groups[0].StopSyncingAsync();
        var asked = bench.Server.Of(Server.Ids).Single();
        Assert.Equal(("src-1", "News", "true", "true"), (asked.One("source_id"), asked.One("source_group"), asked.One("enabled"), asked.One("listed")));
        Assert.Equal("9 2", Own(bench));
        Assert.Empty(bench.Page.Groups);
        Assert.Empty(bench.Page.Contents.LeftOut);
        Assert.Equal("News no longer syncs. Its channels are now your own.", bench.Said.Last());
        Assert.Equal(AdminTvCollectionFocus.Contents, bench.Focused.Last());
    });

    [Fact]
    public void AGroupIsTakenOutWithWhatWasLeftOutOfIt() => AdminTvCollectionBench.Run(Server.WithGroup(), async bench =>
    {
        bench.Server.Lineup.Add(new("5", "Match", "5", "src-1", "Sports"));
        bench.Server.The.Groups.Add(("src-1", "Sports", "following"));
        bench.Server.The.LeftOut = ["1", "5"];
        await bench.OpenAsync();
        await bench.Page.Groups[0].RemoveAsync();
        // On or off, none of its channels is left out of anything any more.
        Assert.Null(bench.Server.Of(Server.Ids).Single().One("enabled"));
        Assert.Equal(["5"], bench.Page.Contents.LeftOut);
        Assert.Equal("Sports", Assert.Single(bench.Page.Groups).Name);
        Assert.Equal("", Own(bench));
        Assert.Equal("News removed", bench.Said.Last());
    });

    [Theory]
    [InlineData("group_missing", "The source no longer lists this group. Its channels return if the group does.", true)]
    [InlineData("source_missing", "The source was deleted, so this group adds nothing.", false)]
    public void AGroupThatIsGoneSaysSoAndIsTakenOutWithoutBeingRead(string state, string text, bool hasSource) => AdminTvCollectionBench.Run(Server.WithGroup(), async bench =>
    {
        bench.Server.The.Groups = [("src-1", "News", state)];
        bench.Server.The.LeftOut = ["1"];
        await bench.OpenAsync();
        var group = bench.Page.Groups[0];
        Assert.Equal((text, false, hasSource), (group.Missing, group.HasChannels, group.SourceHref != null));
        group.Toggle();
        Assert.False(group.IsOpen);
        await group.StopSyncingAsync();
        Assert.Single(bench.Page.Groups);
        await group.RemoveAsync();
        Assert.Empty(bench.Page.Groups);
        Assert.Empty(bench.Page.Contents.LeftOut);
        Assert.Empty(bench.Server.Of(Server.Ids));
    });

    [Fact]
    public void ADeletedSourceHasNoName() => AdminTvCollectionBench.Run(Server.WithGroup(), async bench =>
    {
        bench.Server.The.Groups = [("gone", "News", "source_missing")];
        await bench.OpenAsync();
        Assert.Equal("Deleted source", bench.Page.Groups[0].Source);
    });

    [Fact]
    public void ChannelsThatArriveAfterADiscardAreDropped() => AdminTvCollectionBench.Run(Server.WithGroup(), async bench =>
    {
        await bench.OpenAsync();
        var gate = new TaskCompletionSource();
        bench.Server.Hold = asked => asked.Op == Server.Ids ? gate.Task : null;
        bench.Page.SetName("Desk");
        var ending = bench.Page.Groups[0].StopSyncingAsync();
        Assert.False(bench.Page.Groups[0].CanChange);
        bench.Page.Discard();
        gate.SetResult();
        await ending;
        Assert.Single(bench.Page.Groups);
        Assert.True(bench.Page.Groups[0].CanChange);
        Assert.False(bench.Page.IsDirty);
        Assert.Empty(bench.Said);
    });

    [Fact]
    public void ASyncTooLargeToKeepIsRefusedAndSaid() => AdminTvCollectionBench.Run(Server.WithGroup(), async bench =>
    {
        bench.Server.The.Channels = ["9"];
        bench.Server.Intercept = asked => asked.Op == Server.Ids
            ? AdminTvServer.Json(new() { ["ids"] = AdminTvRow.Strings(Enumerable.Range(0, 10_000).Select(index => $"n{index}")), ["matching"] = 10_000 }) : null;
        await bench.OpenAsync();
        await bench.Page.Groups[0].StopSyncingAsync();
        Assert.Equal("This group has 10,000 channels, more than you can add yourself. Leave it synced or remove it.", bench.Page.Groups[0].Error);
        Assert.Empty(bench.Said);
        Assert.False(bench.Page.Overflow);
        Assert.False(bench.Page.IsDirty);
    });

    [Fact]
    public void ManualOrderIsNamedForWhatAGroupDoesToIt() => AdminTvCollectionBench.Run(Server.WithGroup(), async bench =>
    {
        await bench.OpenAsync();
        Assert.Equal(["Yours first, then by number", "By channel number", "By name"], AdminTvCollectionDetails.Orders.Select(bench.Page.OrderText));
        await bench.Page.Groups[0].RemoveAsync();
        Assert.Equal("Manual order", bench.Page.OrderText("manual"));
        Assert.True(bench.Page.Contents.IsEmpty);
    });

    // --- Profile permissions and who has access ---------------------------------------------------

    [Fact]
    public void EachPanelReadsWhatOnlyItShows() => AdminTvCollectionBench.Run(Server.WithOwn(1), async bench =>
    {
        bench.Server.The.Profiles = [("6", "p3")];
        await bench.OpenAsync();
        var page = bench.Page;
        // The grants are counted while the panel is closed, whatever the guide filter says.
        Assert.Equal("1 profile", page.PermissionsSummary);
        page.SetDefaultVisible(false);
        Assert.True(page.IsDirty);
        Assert.Equal("1 profile", page.PermissionsSummary);
        page.OpenReach();
        await Until(() => page.Reach!.Summary != null, "who has access");
        Assert.Null(page.Accounts);
        Assert.Empty(bench.Server.Of("GET /api/v2/admin/users"));
        page.OpenPermissions();
        await Until(() => page.Accounts != null, "the accounts");
        page.OpenPermissions();
        await bench.SettleAsync();
        Assert.Single(bench.Server.Of("GET /api/v2/admin/users"));
    });

    [Fact]
    public void ProfilesAreGrantedByAccountAndReadWhenAnAccountIsOpened() => AdminTvCollectionBench.Run(Server.WithOwn(1), async bench =>
    {
        bench.Server.The.Profiles = [("6", "p3")];
        await bench.OpenAsync();
        var page = bench.Page;
        Assert.Equal("1 profile", page.PermissionsSummary);
        Assert.Empty(bench.Server.Of("GET /api/v2/admin/users"));
        page.OpenPermissions();
        await Until(() => page.Accounts != null, "the accounts");
        Assert.Null(page.Reach);
        Assert.Equal(["sam", "ana"], page.Accounts!.Select(account => account.Name));
        Assert.Equal(new string?[] { null, "1 granted" }, page.Accounts!.Select(account => account.Granted));
        page.SetAccountSearch(" SAM@ ");
        var sam = Assert.Single(page.Accounts!);
        sam.Toggle();
        await Until(() => sam.Profiles != null, "the profiles");
        Assert.True(sam.OffersAll);
        sam.GrantAll();
        page.SetDefaultVisible(false);
        Assert.Equal("3 profiles \u00B7 1 child profile", page.PermissionsSummary);
        Assert.Equal("Granted to 3 profiles", page.GrantsTitle);
        Assert.Equal(["ana", "sam"], page.GrantGroups.Select(group => group.Title));
        Assert.True(page.IsGranted(sam.Profiles![1]));
        page.Grant([sam.Profiles[1]], false);
        Assert.False(page.IsGranted(sam.Profiles[1]));
        Assert.Equal("1 granted", sam.Granted);
        // Undone by hand, it is no edit any more.
        page.Grant([sam.Profiles[0]], false);
        page.SetDefaultVisible(true);
        Assert.False(page.IsDirty);
    });

    [Fact]
    public void ReadingTheGrantsAgainUnderAnEditKeepsWhatItWasMadeFrom() => AdminTvCollectionBench.Run(Server.WithOwn(1), async bench =>
    {
        bench.Server.The.Profiles = [("6", "p3")];
        await bench.OpenAsync();
        bench.Page.Grant([new() { UserId = "5", ProfileId = "p1", ProfileName = "Sam" }], true);
        bench.Server.The.Profiles.Add(("5", "p2"));
        await bench.Page.RetryGrantsAsync();
        Assert.Equal(["p3", "p1"], bench.Page.Grants.Select(profile => profile.ProfileId));
        await bench.SaveAsync();
        // The grant made elsewhere was not taken for a revoke.
        Assert.Equal(["p3", "p2", "p1"], bench.Server.The.Profiles.Select(profile => profile.Profile));
    });

    [Fact]
    public void WhoHasAccessIsNamed() => AdminTvCollectionBench.Run(Server.WithOwn(1), async bench =>
    {
        bench.Server.ReachItems = new JsonArray(
            JsonNode.Parse("""{"subject":{"kind":"group","name":"Family"},"via":[{"kind":"all"},{"kind":"source_group","source_id":"src-1","group":"News"}],"whole":true}"""),
            JsonNode.Parse("""{"subject":{"kind":"profile","name":"Kid","user_name":"sam","child":true},"via":[{"kind":"collection","collection_id":"3"}],"whole":false}"""));
        await bench.OpenAsync();
        bench.Page.OpenReach();
        var reach = bench.Page.Reach!;
        await Until(() => !reach.IsLoading, "who has access");
        Assert.Equal("Selected groups, accounts, and profiles \u00B7 2 enabled channels", reach.Summary);
        Assert.Equal([new("Group: Family", "Full", "All channels, News in Playlist A"), new("Kid (sam, child)", "Partial", "Collection: Kids")], reach.Rows);
        Assert.Null(reach.EveryoneNotice);
        bench.Server.Mode = "everyone";
        bench.Server.ReachItems = [];
        await reach.ReadAgainAsync();
        Assert.Equal("Open to everyone \u00B7 2 enabled channels", reach.Summary);
        Assert.Equal(("Change access mode", "settings"), reach.EveryoneNotice!.Single(part => part.Tag != null));
        Assert.Contains("only administrators can watch", reach.EmptyText);
    });

    [Fact]
    public void SourceAndAccessNamesStayWhileTheEditorIsOpen() => AdminTvCollectionBench.Run(Server.WithGroup(), async bench =>
    {
        bench.Server.ReachItems = new JsonArray(JsonNode.Parse("""{"subject":{"kind":"group","name":"Family"},"via":[{"kind":"source","source_id":"src-1"},{"kind":"collection","collection_id":"3"}],"whole":true}"""));
        await bench.OpenAsync();
        bench.Page.OpenReach();
        var reach = bench.Page.Reach!;
        await Until(() => !reach.IsLoading, "the access list");
        var before = Assert.Single(reach.Rows);
        bench.Time.Advance(TimeSpan.FromMinutes(6));
        bench.Page.SetName("Edited");
        Assert.Equal("Playlist A", bench.Page.Groups[0].Source);
        Assert.False(reach.IsLoading);
        Assert.Equal(before, Assert.Single(reach.Rows));
    });

    [Fact]
    public void NewsRefreshesTheRecordAndReportsDeletion() => AdminTvCollectionBench.Run(Server.WithGroup(), async bench =>
    {
        await bench.OpenAsync();
        var page = bench.Page;
        bench.Server.The.Name = "New name";
        bench.Server.The.Channels = ["9"];
        bench.Server.The.Revision++;
        page.LineupChanged();
        bench.Time.Advance(TimeSpan.FromSeconds(1));
        await Until(() => page.Details.Name == "New name", "the refreshed record");
        Assert.Equal("9", Own(bench));
        Assert.Equal(bench.Server.The.Etag, page.Record!.Etag);
        bench.Server.The.Groups[0] = ("src-1", "News", "group_missing");
        page.LineupChanged();
        bench.Time.Advance(TimeSpan.FromSeconds(1));
        await Until(() => page.Groups[0].Missing != null, "the missing group");
        Assert.Equal(1, page.Record!.ChannelCount);
        Assert.False(page.Groups[0].HasChannels);
        Assert.False(page.IsDirty);
        await bench.SettleAsync();
        bench.Server.Collections.Clear();
        page.LineupChanged();
        bench.Time.Advance(TimeSpan.FromSeconds(1));
        await Until(() => page.State == AdminTvCollectionState.NotFound, "the deletion");
        Assert.False(page.CanEdit);
    });

    [Fact]
    public void NewsCannotAdvanceTheVersionUnderEdits() => AdminTvCollectionBench.Run(Server.WithOwn(2), async bench =>
    {
        await bench.OpenAsync();
        var etag = bench.Page.Record!.Etag;
        bench.Page.SetName("Mine");
        bench.Page.RemoveChannel("c1");
        bench.Server.The.Name = "Theirs";
        bench.Server.The.Channels = ["c1"];
        bench.Server.The.Revision++;
        bench.Page.LineupChanged();
        bench.Time.Advance(TimeSpan.FromSeconds(1));
        await Until(() => bench.Page.HasConflict, "the conflict");
        Assert.Equal(etag, bench.Page.Record!.Etag);
        Assert.Equal("Mine", bench.Page.Details.Name);
        Assert.Equal("c2", Own(bench));
        Assert.False(bench.Page.CanSave);
    });

    [Fact]
    public void NewsIsReadQuietlyOnceThePageIsAtRest() => AdminTvCollectionBench.Run(Server.WithOwn(2), async bench =>
    {
        await bench.OpenAsync();
        var before = RowReads(bench).Count();
        bench.Page.Shown = false;
        bench.Page.LineupChanged();
        bench.Page.LineupChanged();
        bench.Time.Advance(TimeSpan.FromSeconds(5));
        await AdminTvPage.RestAsync();
        Assert.Equal(before, RowReads(bench).Count());
        bench.Server.Lineup[0] = bench.Server.Lineup[0] with { Name = "Renamed" };
        bench.Page.Shown = true;
        bench.Time.Advance(TimeSpan.FromSeconds(1));
        await Until(() => bench.Page.Own.Rows[0].Name == "Renamed", "the new name");
        Assert.Equal(before + 1, RowReads(bench).Count());
    });
}
