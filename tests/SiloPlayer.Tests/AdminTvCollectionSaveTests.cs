using System.Net;
using System.Text.Json.Nodes;
using SiloPlayer.Core.Models.Admin;
using SiloPlayer.Core.Services.Admin;
using Server = SiloPlayer.Tests.AdminTvCollectionServer;

namespace SiloPlayer.Tests;

/// <summary>The one save of a collection's page: what is written, in which order, and what stays when a part is refused.</summary>
public sealed class AdminTvCollectionSaveTests
{
    private static void Is(string expected, JsonObject? body) => Assert.True(JsonNode.DeepEquals(JsonNode.Parse(expected), body), body?.ToJsonString());
    private static AdminTvCollectionProfile Kid => new() { UserId = "5", ProfileId = "p2", UserName = "sam", ProfileName = "Kid", IsChild = true };
    private static AdminTvCollectionProfile Ana => new() { UserId = "6", ProfileId = "p3", UserName = "ana", ProfileName = "Ana" };

    [Fact]
    public void ARevokeComesBeforeEverythingAndAGrantAfterIt() => AdminTvCollectionBench.Run(Granted(Server.WithOwn(3)), async bench =>
    {
        await bench.OpenAsync();
        var page = bench.Page;
        page.SetName("Desk");
        page.MoveChannel(0, 2);
        page.Grant([Kid], false);
        page.Grant([Ana], true);
        Assert.Equal("Unsaved: Details, channels, profile permissions", page.SaveMessage);
        await bench.SaveAsync();
        Assert.Equal([Server.PutProfiles, Server.Patch, Server.Put, Server.PutProfiles], bench.Server.Writes);
        Is("""{"profiles":[]}""", bench.Server.Of(Server.PutProfiles).First().Body);
        Is("""{"name":"Desk"}""", bench.Server.Of(Server.Patch).Single().Body);
        Is("""{"channel_ids":["c2","c3","c1"],"groups":[],"left_out_channel_ids":[]}""", bench.Server.Of(Server.Put).Single().Body);
        Is("""{"profiles":[{"user_id":"6","profile_id":"p3"}]}""", bench.Server.Of(Server.PutProfiles).Last().Body);
        // Each guarded write goes at the version the one before it answered.
        Assert.Equal(["\"3-1\"", "\"3-2\""], [bench.Server.Of(Server.Patch).Single().IfMatch, bench.Server.Of(Server.Put).Single().IfMatch]);
        Assert.Equal(["Collection saved"], bench.Toasts);
        Assert.False(page.IsDirty);
        Assert.Equal(AdminTvCollectionFocus.Details, bench.Focused.Last());
        Assert.Equal((1L, "Desk"), (page.Record!.GrantedProfileCount, page.Record.Name));
    });

    private static Server Granted(Server server)
    {
        server.The.Profiles = [("5", "p2")];
        return server;
    }

    [Fact]
    public void AChildLosesTheCollectionEvenWhenItsContentsAreRefused() => AdminTvCollectionBench.Run(Granted(Server.WithGroup()), async bench =>
    {
        await bench.OpenAsync();
        bench.Server.Intercept = asked => asked.Op == Server.Put ? AdminTvServer.Problem(500, "internal_error", "The save broke.") : null;
        bench.Page.Edit(now => now.WithLeftOut("1", new("src-1", "News"), true));
        bench.Page.Grant([Kid], false);
        await bench.SaveAsync();
        Assert.Equal([Server.PutProfiles, Server.Put], bench.Server.Writes);
        Assert.Empty(bench.Server.The.Profiles);
        Assert.NotNull(bench.Page.WriteError);
        Assert.Empty(bench.Toasts);
        // The edits are still there, and the next press tries again without taking the profile away twice.
        Assert.True(bench.Page.IsDirty);
        Assert.Equal("Try again", bench.Page.SaveLabel);
        bench.Server.Intercept = _ => null;
        await bench.SaveAsync();
        Assert.Equal([Server.PutProfiles, Server.Put, Server.Put], bench.Server.Writes);
        Assert.False(bench.Page.IsDirty);
    });

    [Fact]
    public void ARevokedProfileCanBeGrantedAgainAfterTheContentsFail() => AdminTvCollectionBench.Run(Granted(Server.WithOwn(2)), async bench =>
    {
        await bench.OpenAsync();
        var page = bench.Page;
        page.Grant([Kid], false);
        page.RemoveChannel("c1");
        bench.Server.Intercept = asked => asked.Op == Server.Put ? AdminTvServer.Problem(500, "internal_error", "No.") : null;
        await bench.SaveAsync();
        Assert.Empty(bench.Server.The.Profiles);
        Assert.Equal("Unsaved: channels", page.SaveMessage);
        page.Grant([Kid], true);
        bench.Server.Intercept = _ => null;
        await bench.SaveAsync();
        Assert.Equal([Server.PutProfiles, Server.Put, Server.Put, Server.PutProfiles], bench.Server.Writes);
        Assert.Equal([("5", "p2")], bench.Server.The.Profiles);
        Assert.True(page.IsGranted(Kid));
        Assert.False(page.IsDirty);
    });

    [Fact]
    public void UndoingGrantEditsFollowsLaterReads() => AdminTvCollectionBench.Run(Server.WithOwn(1), async bench =>
    {
        await bench.OpenAsync();
        bench.Page.Grant([Ana], true);
        bench.Page.Grant([Ana], false);
        Assert.False(bench.Page.IsDirty);
        bench.Server.The.Profiles.Add(("5", "p2"));
        await bench.Page.RetryGrantsAsync();
        Assert.True(bench.Page.IsGranted(Kid));
        Assert.Equal(1, bench.Page.ChildProfiles);
    });

    [Fact]
    public void SaveWaitsForAGroupEdit() => AdminTvCollectionBench.Run(Server.WithGroup(), async bench =>
    {
        await bench.OpenAsync();
        var gate = new TaskCompletionSource();
        bench.Server.Hold = asked => asked.Op == Server.Ids ? gate.Task : null;
        bench.Page.SetName("Desk");
        var ending = bench.Page.Groups[0].StopSyncingAsync();
        Assert.False(bench.Page.CanSave);
        await bench.Page.SaveAsync();
        Assert.Empty(bench.Server.Writes);
        gate.SetResult();
        await ending;
        Assert.True(bench.Page.CanSave);
        await bench.SaveAsync();
        Assert.Equal([Server.Patch, Server.Put], bench.Server.Writes);
        Assert.Empty(bench.Server.The.Groups);
        Assert.Equal(["1", "2"], bench.Server.The.Channels);
    });

    [Fact]
    public void WhatLandedStaysSavedWhenALaterWriteIsRefused() => AdminTvCollectionBench.Run(Server.WithOwn(2), async bench =>
    {
        await bench.OpenAsync();
        bench.Server.Intercept = asked => asked.Op != Server.Put ? null : AdminTvServer.Json(new()
        {
            ["type"] = "https://silo.test/docs/api/v2/problems/validation_failed", ["title"] = "Invalid", ["status"] = 422, ["detail"] = "A channel does not exist.",
            ["errors"] = new JsonArray(new JsonObject { ["location"] = "body.channel_ids[0]", ["code"] = "not_found", ["detail"] = "no such channel" }),
        }, 422);
        bench.Page.SetName("Desk");
        bench.Page.MoveChannel(0, 1);
        await bench.SaveAsync();
        Assert.Equal("Desk", bench.Page.Record!.Name);
        Assert.Equal("Unsaved: channels", bench.Page.SaveMessage);
        Assert.Equal("channel_ids[0]", Assert.Single(bench.Page.WriteError!.Others).Member);
        bench.Server.Intercept = _ => null;
        await bench.SaveAsync();
        Assert.Single(bench.Server.Of(Server.Patch));
        // The version is the one the details left.
        Assert.Equal("\"3-2\"", bench.Server.Of(Server.Put).Last().IfMatch);
        Assert.False(bench.Page.IsDirty);
    });

    [Fact]
    public void ARefusedNameIsSaidAtItsFieldUntilItIsEdited() => AdminTvCollectionBench.Run(Server.WithOwn(1), async bench =>
    {
        await bench.OpenAsync();
        bench.Server.Intercept = asked => asked.Op != Server.Patch ? null : AdminTvServer.Json(new()
        {
            ["type"] = "https://silo.test/docs/api/v2/problems/validation_failed", ["title"] = "Invalid", ["status"] = 422, ["detail"] = "Invalid.",
            ["errors"] = new JsonArray(new JsonObject { ["location"] = "body.name", ["code"] = "custom", ["detail"] = "Pick another name." }),
        }, 422);
        bench.Page.SetName("Desk");
        await bench.SaveAsync();
        Assert.NotEqual("", bench.Page.NameError);
        Assert.Null(bench.Page.WriteError);
        bench.Page.SetName("Desk 2");
        Assert.Equal("", bench.Page.NameError);
        Assert.Equal("Save", bench.Page.SaveLabel);
    });

    [Fact]
    public void ACollectionNeedsAName() => AdminTvCollectionBench.Run(Server.WithOwn(1), async bench =>
    {
        await bench.OpenAsync();
        bench.Page.SetName("  ");
        await bench.Page.SaveAsync();
        Assert.Equal("Enter a name.", bench.Page.NameError);
        Assert.Equal([AdminTvCollectionFocus.Name], bench.Focused);
        Assert.Empty(bench.Server.Writes);
    });

    [Fact]
    public void AGrantMadeElsewhereStaysAndOnlyWhatWasUntickedIsTakenAway() => AdminTvCollectionBench.Run(Granted(Server.WithOwn(1)), async bench =>
    {
        await bench.OpenAsync();
        bench.Page.Grant([Kid], false);
        bench.Server.The.Profiles.Add(("6", "p3"));
        await bench.SaveAsync();
        Assert.Equal([("6", "p3")], bench.Server.The.Profiles);
        // Contents were not changed, so it is one write.
        Assert.Equal([Server.PutProfiles], bench.Server.Writes);
        Assert.Equal("Ana", Assert.Single(bench.Page.Grants).ProfileName);
    });

    [Fact]
    public void TooManyProfilesAreSaidBeforeAnythingIsWritten() => AdminTvCollectionBench.Run(Server.WithOwn(2), async bench =>
    {
        await bench.OpenAsync();
        bench.Page.SetName("Desk");
        bench.Page.Grant([Ana], true);
        // 500 others were granted it meanwhile.
        bench.Server.The.Profiles = [.. Enumerable.Range(0, 500).Select(index => ("9", $"x{index}"))];
        await bench.SaveAsync();
        Assert.Empty(bench.Server.Writes);
        Assert.Empty(bench.Toasts);
        Assert.Equal(501, bench.Page.Grants.Count);
        Assert.Equal("Up to 500 profiles can be granted access. Remove some profiles before saving.", bench.Page.SaveMessage);
        Assert.False(bench.Page.CanSave);
        bench.Page.Grant([.. bench.Page.Grants.Take(1)], false);
        Assert.True(bench.Page.CanSave);
        await bench.SaveAsync();
        Assert.Equal([Server.Patch, Server.PutProfiles], bench.Server.Writes);
        Assert.Equal(500, bench.Server.The.Profiles.Count);
    });

    [Fact]
    public void AfterAConflictTheOtherListIsShownAndThisOneIsPutBackOnlyOnPurpose() => AdminTvCollectionBench.Run(Server.WithOwn(3), async bench =>
    {
        await bench.OpenAsync();
        var page = bench.Page;
        page.SetOrder("name");
        page.MoveChannel(0, 2);
        // Another administrator renamed it and took a channel out.
        bench.Server.The.Name = "Theirs";
        bench.Server.The.Channels = ["c1", "c3"];
        bench.Server.The.Revision++;
        await bench.SaveAsync();
        Assert.True(page.HasConflict);
        Assert.Null(page.WriteError);
        Assert.False(page.CanSave);
        Assert.Equal("Reload the latest version to save.", page.SaveMessage);
        await page.ReloadAsync();
        await bench.SettleAsync();
        Assert.False(page.HasConflict);
        Assert.Equal(new AdminTvCollectionDetails("Theirs", true, "name"), page.Details);
        Assert.Equal(["c1", "c3"], page.Contents.ChannelIds);
        Assert.Equal(new AdminTvCollectionReloaded("Reloaded latest values for: Name.", "Unsaved edits kept: Channel order.", null), page.Reloaded);
        Assert.True(page.HasShelved);
        page.UseShelved();
        Assert.Equal(["c2", "c3", "c1"], page.Contents.ChannelIds);
        Assert.False(page.HasShelved);
        await bench.SettleAsync();
        await bench.SaveAsync();
        Assert.Equal(["c2", "c3", "c1"], bench.Server.The.Channels);
        Assert.Equal("Theirs", bench.Server.The.Name);
        Assert.Null(page.Reloaded);
    });

    [Fact]
    public void AReloadNamesTheGuideFilterByItsTitle() => AdminTvCollectionBench.Run(Server.WithOwn(1), async bench =>
    {
        await bench.OpenAsync();
        var page = bench.Page;
        page.SetDefaultVisible(false);
        bench.Server.The.Name = "Theirs";
        bench.Server.The.Revision++;
        await bench.SaveAsync();
        await page.ReloadAsync();
        await bench.SettleAsync();
        Assert.Equal("Unsaved edits kept: Guide filter.", page.Reloaded!.Kept);
    });

    [Fact]
    public void RestoringAShelvedGroupDeductsOwnAndLeftOutChannelsOnlyOnce() => AdminTvCollectionBench.Run(Server.WithGroup(), async bench =>
    {
        bench.Server.Lineup.Add(new("3", "Charlie", "3", "src-1", "News"));
        bench.Server.The.Channels = ["2", "7"];
        bench.Server.The.LeftOut = ["1"];
        await bench.OpenAsync();
        var page = bench.Page;
        page.MoveChannel(0, 1);
        bench.Server.The.Groups.Clear();
        bench.Server.The.LeftOut.Clear();
        bench.Server.The.Revision++;
        await bench.SaveAsync();
        Assert.True(page.HasConflict);
        await page.ReloadAsync();
        await bench.SettleAsync();
        Assert.True(page.HasShelved);
        Assert.Empty(page.Groups);

        page.UseShelved();
        await bench.SettleAsync();
        var row = Assert.Single(page.Groups);
        Assert.Equal("1 channel \u00B7 1 left out", row.Facts);
        for (var read = 0; read < 3; read++)
        {
            await row.RetryChannelsAsync();
            Assert.False(row.ChannelsFailed);
            Assert.Equal("1 channel \u00B7 1 left out", row.Facts);
        }
    });

    [Fact]
    public void AListSetAsideIsLostOnlyWhenItIsDiscarded() => AdminTvCollectionBench.Run(Server.WithOwn(3), async bench =>
    {
        await bench.OpenAsync();
        bench.Page.MoveChannel(0, 2);
        bench.Server.The.Channels = ["c3"];
        bench.Server.The.Revision++;
        await bench.SaveAsync();
        await bench.Page.ReloadAsync();
        await bench.SettleAsync();
        // Nothing is dirty, and leaving would still lose it.
        Assert.False(bench.Page.IsDirty);
        Assert.True(bench.Page.RequiresLeaveConfirmation);
        bench.Page.DiscardShelved();
        Assert.False(bench.Page.RequiresLeaveConfirmation);
        Assert.Equal(["c3"], bench.Page.Contents.ChannelIds);
    });

    [Fact]
    public void SavingAnotherListAndReloadingCannotLoseTheShelf() => AdminTvCollectionBench.Run(Server.WithOwn(3), async bench =>
    {
        await bench.OpenAsync();
        var page = bench.Page;
        page.MoveChannel(0, 2);
        bench.Server.The.Channels = ["c1", "c2"];
        bench.Server.The.Revision++;
        await bench.SaveAsync();
        await page.ReloadAsync();
        page.RemoveChannel("c2");
        await bench.SaveAsync();
        Assert.Equal(["c1"], bench.Server.The.Channels);
        Assert.True(page.HasShelved && page.RequiresLeaveConfirmation);
        page.RemoveChannel("c1");
        bench.Server.The.Channels = ["c3"];
        bench.Server.The.Revision++;
        await bench.SaveAsync();
        await page.ReloadAsync();
        Assert.True(page.HasConflict);
        Assert.Empty(page.Contents.ChannelIds);
        page.UseShelved();
        Assert.Equal(["c2", "c3", "c1"], page.Contents.ChannelIds);
    });

    [Fact]
    public void WhitespaceDoesNotOverwriteAConcurrentRename() => AdminTvCollectionBench.Run(Server.WithOwn(1), async bench =>
    {
        await bench.OpenAsync();
        bench.Page.SetName(" Kids ");
        bench.Page.SetOrder("name");
        bench.Server.The.Name = "Family";
        bench.Server.The.Revision++;
        await bench.SaveAsync();
        await bench.Page.ReloadAsync();
        Assert.Equal("Family", bench.Page.Details.Name);
        await bench.SaveAsync();
        Is("""{"channel_order":"name"}""", bench.Server.Of(Server.Patch).Last().Body);
        Assert.Equal("Family", bench.Server.The.Name);
    });

    [Fact]
    public void AFieldBothChangedIsKeptWithAWarning() => AdminTvCollectionBench.Run(Server.WithOwn(1), async bench =>
    {
        await bench.OpenAsync();
        bench.Page.SetName("Mine");
        bench.Server.The.Name = "Theirs";
        bench.Server.The.Revision++;
        await bench.SaveAsync();
        await bench.Page.ReloadAsync();
        await bench.SettleAsync();
        Assert.Equal("Mine", bench.Page.Details.Name);
        Assert.Equal("Reloaded. No other fields changed.", bench.Page.Reloaded!.Updated);
        Assert.Equal("Another admin also edited Name. Saving will overwrite their changes.", bench.Page.Reloaded.Overwrites);
        await bench.SaveAsync();
        Assert.Equal("Mine", bench.Server.The.Name);
    });

    [Fact]
    public void AReloadThatFailsKeepsTheConflict() => AdminTvCollectionBench.Run(Server.WithOwn(1), async bench =>
    {
        await bench.OpenAsync();
        bench.Page.SetName("Mine");
        bench.Server.The.Revision++;
        await bench.SaveAsync();
        bench.Server.Intercept = asked => asked.Op == Server.Get ? AdminTvServer.Problem(503, "unavailable", "Not now.") : null;
        await bench.Page.ReloadAsync();
        Assert.True(bench.Page.HasConflict);
        Assert.NotNull(bench.Page.WriteError);
        Assert.Equal("Mine", bench.Page.Details.Name);
        Assert.True(bench.Page.CanEdit);
    });

    [Fact]
    public void ACountThatARefreshChangedIsNotAnEdit() => AdminTvCollectionBench.Run(Server.WithGroup(), async bench =>
    {
        await bench.OpenAsync();
        bench.Page.SetName("Desk");
        bench.Server.Lineup.RemoveAll(channel => channel.Id == "2");
        await bench.SaveAsync();
        Assert.Equal([Server.Patch], bench.Server.Writes);
        Assert.Equal(1, bench.Page.Contents.Groups[0].ChannelCount);
        Assert.False(bench.Page.IsDirty);
    });

    [Fact]
    public void NothingIsWrittenTwiceNorEditedWhileASaveRuns() => AdminTvCollectionBench.Run(Server.WithOwn(2), async bench =>
    {
        await bench.OpenAsync();
        var gate = new TaskCompletionSource();
        bench.Server.Hold = asked => asked.Op == Server.Patch ? gate.Task : null;
        bench.Page.SetName("Desk");
        var first = bench.Page.SaveAsync();
        var second = bench.Page.SaveAsync();
        Assert.True(bench.Page.IsBusy);
        Assert.Equal("Saving...", bench.Page.SaveLabel);
        bench.Page.SetName("Late");
        bench.Page.RemoveChannel("c1");
        bench.Page.Discard();
        Assert.Equal("Desk", bench.Page.Details.Name);
        gate.SetResult();
        await Task.WhenAll(first, second);
        Assert.Equal([Server.Patch], bench.Server.Writes);
        Assert.Equal(["c1", "c2"], bench.Page.Contents.ChannelIds);
    });

    [Fact]
    public void ADeletedCollectionTakesItsEditsWithIt() => AdminTvCollectionBench.Run(Server.WithOwn(1), async bench =>
    {
        bench.List.Open();
        await AdminTvCollectionBench.UntilAsync(() => bench.List.Rows != null, "the list");
        bench.List.Suspend();
        await bench.OpenAsync();
        bench.Page.SetName("Desk");
        // The one on screen is out of date: the page's own notice offers the reload.
        bench.Server.The.Revision++;
        bench.Page.AskDelete();
        await bench.Page.ConfirmDeleteAsync();
        Assert.True(bench.Page is { HasConflict: true, AskingDelete: false, IsDeleted: false });
        await bench.Page.ReloadAsync();
        await bench.SettleAsync();
        bench.Page.AskDelete();
        Assert.Equal("Delete Kids?", bench.Page.DeleteTitle);
        await bench.Page.ConfirmDeleteAsync();
        Assert.True(bench.Page is { IsDeleted: true, IsDirty: false, RequiresLeaveConfirmation: false });
        Assert.Equal(["Kids deleted"], bench.Toasts);
        // The list does not show it for a moment when it is opened again.
        bench.Page.Suspend();
        bench.List.Open();
        Assert.Empty(bench.List.Rows!);
    });

    [Fact]
    public void ADeleteThatFailsIsSaidInItsQuestion() => AdminTvCollectionBench.Run(Server.WithOwn(1), async bench =>
    {
        await bench.OpenAsync();
        bench.Server.Intercept = asked => asked.Op.StartsWith("DELETE", StringComparison.Ordinal) ? AdminTvServer.Problem((int)HttpStatusCode.ServiceUnavailable, "unavailable", "Not now.") : null;
        bench.Page.AskDelete();
        await bench.Page.ConfirmDeleteAsync();
        Assert.True(bench.Page.AskingDelete);
        Assert.NotEqual("", bench.Page.DeleteError);
        bench.Page.CloseDelete();
        Assert.True(bench.Page is { AskingDelete: false, DeleteError: "" });
    });
}
