using System.Net;
using System.Text.Json.Nodes;
using SiloPlayer.Core.Services.Admin;
using static SiloPlayer.Tests.AdminTvSourcesPump;

namespace SiloPlayer.Tests;

/// <summary>The page of one source, and of one guide source.</summary>
public sealed class AdminTvSourceEditorTests
{
    private const string Get = "GET /sources/s1";
    private const string Patch = "PATCH /sources/s1";
    private const string Refresh = "POST /sources/s1/refresh";

    private static AdminTvSourcesBench Bench(params (string, JsonNode?)[] over)
    {
        var bench = new AdminTvSourcesBench();
        bench.Server.Sources = [AdminTvSourcesServer.Source("s1", over)];
        bench.Server.Guides = [AdminTvSourcesServer.Guide()];
        return bench;
    }

    /// <summary>The server takes a write: the stored source has what was sent, and a validator of its own.</summary>
    private static void TakesWrites(AdminTvSourcesBench bench, params (string, JsonNode?)[] answered)
    {
        var version = 1;
        bench.Server.On(Patch, call =>
        {
            var stored = AdminTvSourcesServer.With((JsonObject)bench.Server.Sources[0].DeepClone(), ("etag", $"\"s1-{++version}\""), ("updated_at", "2026-11-14T12:00:00Z"));
            foreach (var (name, value) in call.Body!)
                if (name is not ("playlist" or "tuner")) stored[name] = value?.DeepClone();
                else stored["status"] = "never_refreshed";
            bench.Server.Sources = [stored];
            return AdminTvSourcesServer.Json(AdminTvSourcesServer.With((JsonObject)stored.DeepClone(), [.. answered.Select(pair => (pair.Item1, pair.Item2?.DeepClone()))]));
        });
    }

    private static string Sent(AdminTvSourcesBench bench, int at = 0) => bench.Server.Calls(Patch)[at].Body!.ToJsonString();

    [Fact]
    public void ASourceThatIsGoneIsNotFoundAndOneThatCannotBeReadIsTriedAgain() => Run(async () =>
    {
        using var bench = Bench();
        var gone = bench.Source();
        gone.Open("s7");
        await UntilAsync(() => gone.NotFound, "the answer");
        Assert.Null(gone.LoadError);
        bench.Server.On(Get, _ => AdminTvSourcesServer.Problem(500, "internal", "Broken."));
        var page = bench.Source();
        page.Open("s1");
        await UntilAsync(() => page.LoadError != null, "the failure");
        Assert.Equal("Broken.", page.LoadError);
        bench.Server.Routes.Clear();
        await page.RetryLoadAsync();
        Assert.Equal("Harbour list", page.Record?.Name);
        Assert.Null(page.LoadError);
        Assert.False(page.IsDirty);
        Assert.False(page.RequiresLeaveConfirmation);
        Assert.Equal("Use source numbers \u00B7 New channels start disabled \u00B7 Unlisted channels removed after 7 days", page.SettingsSummary);
        Assert.Equal("Source is enabled. Its enabled channels appear in the guide.", page.Subtitle);
    });

    [Fact]
    public void ASaveSendsTheEditsUnderTheValidatorAndSaysWhatItEnabled() => Run(async () =>
    {
        using var bench = Bench();
        TakesWrites(bench, ("turned_on", 5));
        var page = await bench.OpenSourceAsync();
        var focused = new List<AdminTvSourceField>();
        page.FocusAsked += focused.Add;
        page.SetName("Roof");
        page.SetAddress(new(AdminTvAddressMode.Url, "https://example.test/new"));
        Assert.True(page.IsDirty);
        Assert.Equal("Unsaved: Details, Address", page.SaveMessage);
        await page.SaveAsync();
        Assert.Equal("""{"name":"Roof","playlist":{"url":"https://example.test/new"}}""", Sent(bench));
        Assert.Equal("\"s1-1\"", bench.Server.Calls(Patch)[0].IfMatch);
        Assert.False(page.IsDirty);
        Assert.Equal(AdminTvAddressDraft.Keep, page.Address);
        Assert.Equal("Source saved. Enabled 5 channels.", Assert.Single(bench.Toasts).Message);
        Assert.Equal([AdminTvSourceField.Details], focused);
        page.SetInferKinds(false);
        await page.SaveAsync();
        Assert.Equal("\"s1-2\"", bench.Server.Calls(Patch)[1].IfMatch);
        // Going back to what is stored is no edit.
        page.SetInferKinds(true);
        page.SetInferKinds(false);
        Assert.False(page.IsDirty);
    });

    [Fact]
    public void AFieldThatIsWrongIsSaidAndMovedToBeforeAnythingIsSent() => Run(async () =>
    {
        using var bench = Bench();
        var page = await bench.OpenSourceAsync();
        var focused = new List<AdminTvSourceField>();
        page.FocusAsked += focused.Add;
        page.SetStreamLimit("17");
        page.SetRemoveDays("400");
        Assert.True(page.IsDirty);
        Assert.False(page.HasRefusal);
        await page.SaveAsync();
        Assert.Equal("Enter a whole number from 1 to 16.", page.LimitError);
        Assert.Equal("Enter a whole number of days from 0 to 365.", page.RemoveDaysError);
        Assert.True(page.HasRefusal);
        Assert.Equal([AdminTvSourceField.StreamLimit], focused);
        page.SetStreamLimit("3");
        Assert.Null(page.LimitError);
        page.SetNumberMode("list_order");
        page.SetNumberStart("0");
        await page.SaveAsync();
        Assert.Equal("Enter a whole number from 1 to 1,000,000.", page.NumberStartError);
        Assert.Empty(bench.Server.Writes);
        page.Discard();
        Assert.False(page.HasRefusal);
        Assert.False(page.IsDirty);
        Assert.Equal("2", page.Draft!.StreamLimit);
    });

    [Fact]
    public void ARefusalIsSaidOnceAtItsFieldAndGoesWithTheNextEdit() => Run(async () =>
    {
        using var bench = Bench();
        bench.Server.On(Patch, _ => AdminTvSourcesServer.Problem(422, "validation_failed", "The source could not be saved.", "body.name", "Taken."));
        var page = await bench.OpenSourceAsync();
        page.SetName("Roof");
        await page.SaveAsync();
        Assert.Equal("Taken.", page.NameError);
        Assert.Null(page.WriteError);
        Assert.Equal("Try again", page.SaveLabel);
        page.SetName("Roof 2");
        Assert.Null(page.NameError);
        // One the form has no field for is said with its member.
        bench.Server.On(Patch, _ => AdminTvSourcesServer.Problem(422, "validation_failed", "The source could not be saved.", "body.color", "Unknown."));
        await page.SaveAsync();
        Assert.Equal("The source could not be saved.", page.WriteError!.Text);
        Assert.Equal([("color", "Unknown.")], page.WriteError.Unplaced);
        // A failed save is about the edits: without one it is not said.
        page.SetName("Harbour list");
        Assert.Null(page.WriteError);
    });

    [Fact]
    public void NumberingAgainIsAskedFirst() => Run(async () =>
    {
        using var bench = Bench();
        TakesWrites(bench);
        var page = await bench.OpenSourceAsync();
        page.SetNumberMode("list_order");
        page.SetNumberStart("1000");
        await page.SaveAsync();
        Assert.Empty(bench.Server.Writes);
        Assert.True(page.AskingSave is { Kind: AdminTvSaveQuestionKind.Renumber, Count: 6, Value: 1000 });
        Assert.Equal("Renumbers 6 channels starting from 1000 in the order they were added. Manual channel numbers are kept.", page.AskingSave!.Question.Description);
        page.CloseSaveQuestion();
        Assert.True(page.IsDirty);
        await page.SaveAsync();
        await page.ConfirmSaveAsync();
        Assert.Equal("""{"number_mode":"list_order","number_start":1000}""", Sent(bench));
        // An edit that numbers nothing is not asked about.
        page.SetName("Roof");
        await page.SaveAsync();
        Assert.Null(page.AskingSave);
        Assert.Equal("""{"name":"Roof"}""", Sent(bench, 1));
        page.SetNumberStart("5");
        await page.SaveAsync();
        Assert.Equal(AdminTvSaveQuestionKind.Renumber, page.AskingSave?.Kind);
    });

    [Fact]
    public void ALowerRemovalWindowIsAskedAboutWhenItMakesChannelsDue() => Run(async () =>
    {
        using var bench = Bench();
        TakesWrites(bench);
        var held = bench.Server.Hold("GET /sources/s1/removal-due");
        var page = await bench.OpenSourceAsync();
        page.SetRemoveDays("0");
        var save = page.SaveAsync();
        // The count is part of the save.
        Assert.True(page.IsBusy);
        held.SetResult(AdminTvSourcesServer.Json(new() { ["removal_due_count"] = 3 }));
        await save;
        Assert.False(page.IsBusy);
        Assert.Equal("remove_unlisted_after_days=0", Assert.Single(bench.Server.Calls("GET /sources/s1/removal-due")).Query);
        Assert.True(page.AskingSave is { Kind: AdminTvSaveQuestionKind.Lower, Count: 3, Value: 0 });
        Assert.True(page.AskingSave!.Question.Destructive);
        Assert.StartsWith("At 0 days, unlisted channels are removed on the first missed refresh.", page.AskingSave.Question.Description);
        Assert.Empty(bench.Toasts);
        await page.ConfirmSaveAsync();
        Assert.Equal("""{"remove_unlisted_after_days":0}""", Sent(bench));
        // It is not counted twice, and a longer window is not counted at all.
        page.SetRemoveDays("30");
        await page.SaveAsync();
        Assert.Single(bench.Server.Calls("GET /sources/s1/removal-due"));
        // Nothing due, nothing asked.
        bench.Server.On("GET /sources/s1/removal-due", new JsonObject { ["removal_due_count"] = 0 });
        page.SetRemoveDays("3");
        await page.SaveAsync();
        Assert.Null(page.AskingSave);
        Assert.Equal("""{"remove_unlisted_after_days":3}""", Sent(bench, 2));
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AListRefreshInvalidatesTheRemovalCountEvenUnderTheSameValidator(bool pending) => Run(async () =>
    {
        using var bench = Bench();
        const string due = "GET /sources/s1/removal-due";
        var held = bench.Server.Hold(due);
        var page = await bench.OpenSourceAsync();
        page.SetRemoveDays("0");
        var saving = page.SaveAsync();
        if (!pending)
        {
            held.SetResult(AdminTvSourcesServer.Json(new() { ["removal_due_count"] = 1 }));
            await saving;
            Assert.True(page.AskingSave is { Kind: AdminTvSaveQuestionKind.Lower, Count: 1 });
        }

        bench.Server.Sources = [AdminTvSourcesServer.Source("s1", ("last_refresh_at", "2026-11-14T11:00:00Z"), ("present_count", 3))];
        await bench.Store.Sources.ReadAgainAsync();
        if (pending)
        {
            held.SetResult(AdminTvSourcesServer.Json(new() { ["removal_due_count"] = 0 }));
            await saving;
        }
        await UntilAsync(() => page.AskingSave == null, "the old removal question to close");
        await page.ConfirmSaveAsync();
        Assert.Empty(bench.Server.Calls(Patch));
        Assert.Empty(bench.Toasts);
        Assert.True(page.CanSave);
        Assert.Contains("save again", page.WriteError!.Text);
        bench.Server.On(due, new JsonObject { ["removal_due_count"] = 3 });
        await page.SaveAsync();
        Assert.Null(page.WriteError);
        Assert.True(page.AskingSave is { Kind: AdminTvSaveQuestionKind.Lower, Count: 3 });
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ARemovalPreviewNeedsNoRetryWhenTheEditWasAlreadyApplied(bool questionOpen) => Run(async () =>
    {
        using var bench = Bench();
        bench.Server.On(Refresh, AdminTvSourcesServer.Job("succeeded"));
        var page = await bench.OpenSourceAsync();
        var detail = bench.Server.Hold(Get);
        var refresh = page.RefreshAsync();
        await UntilAsync(() => bench.Server.Calls(Get).Count == 2, "the status read");
        var due = bench.Server.Hold("GET /sources/s1/removal-due");
        page.SetRemoveDays("0");
        var saving = page.SaveAsync();
        if (questionOpen)
        {
            due.SetResult(AdminTvSourcesServer.Json(new() { ["removal_due_count"] = 2 }));
            await saving;
            Assert.NotNull(page.AskingSave);
        }
        bench.Server.Sources = [AdminTvSourcesServer.Source("s1", ("etag", "\"s1-2\""), ("remove_unlisted_after_days", 0))];
        detail.SetResult(AdminTvSourcesServer.Json(bench.Server.Sources[0]));
        await refresh;
        if (!questionOpen)
        {
            due.SetResult(AdminTvSourcesServer.Json(new() { ["removal_due_count"] = 2 }));
            await saving;
        }
        Assert.Null(page.AskingSave);
        Assert.False(page.IsDirty);
        Assert.Null(page.WriteError);
        Assert.Empty(bench.Server.Calls(Patch));
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AnIdenticalDetailReadKeepsTheRemovalPreview(bool questionOpen) => Run(async () =>
    {
        using var bench = Bench(("followed_groups", new JsonArray("News")));
        TakesWrites(bench);
        bench.Server.On(Refresh, AdminTvSourcesServer.Job("succeeded"));
        var page = await bench.OpenSourceAsync();
        var detail = bench.Server.Hold(Get);
        var refresh = page.RefreshAsync();
        await UntilAsync(() => bench.Server.Calls(Get).Count == 2, "the status read");
        var due = bench.Server.Hold("GET /sources/s1/removal-due");
        page.SetRemoveDays("0");
        var saving = page.SaveAsync();
        if (questionOpen)
        {
            due.SetResult(AdminTvSourcesServer.Json(new() { ["removal_due_count"] = 2 }));
            await saving;
            Assert.Equal(2, page.AskingSave!.Count);
        }
        detail.SetResult(AdminTvSourcesServer.Json(bench.Server.Sources[0]));
        await refresh;
        if (questionOpen)
        {
            Assert.Equal(2, page.AskingSave!.Count);
            await page.ConfirmSaveAsync();
        }
        else
        {
            due.SetResult(AdminTvSourcesServer.Json(new() { ["removal_due_count"] = 0 }));
            await saving;
        }
        Assert.Equal("\"s1-1\"", Assert.Single(bench.Server.Calls(Patch)).IfMatch);
        Assert.Equal("""{"remove_unlisted_after_days":0}""", Sent(bench));
        Assert.False(page.IsDirty);
    });

    [Fact]
    public void AConflictKeepsWhatWasEnteredUntilTheLatestWasRead() => Run(async () =>
    {
        using var bench = Bench();
        var page = await bench.OpenSourceAsync();
        bench.Server.On(Patch, _ => AdminTvSourcesServer.Problem(412, "precondition_failed", "Changed."));
        page.SetName("Mine");
        page.SetAddress(new(AdminTvAddressMode.Url, "https://example.test/new"));
        await page.SaveAsync();
        Assert.True(page.HasConflict);
        Assert.Null(page.WriteError);
        Assert.Equal("Reload the latest version to save.", page.SaveMessage);
        await page.SaveAsync();
        page.AskSwitch(false);
        Assert.Null(page.AskingSwitch);
        Assert.Single(bench.Server.Writes);
        bench.Server.Sources = [AdminTvSourcesServer.Source("s1", ("etag", "\"s1-9\""), ("name", "Theirs"), ("stream_limit", 5))];
        TakesWrites(bench);
        await page.ReloadAsync();
        Assert.False(page.HasConflict);
        Assert.Equal(("Mine", "5"), (page.Draft!.Name, page.Draft.StreamLimit));
        // The address stays, but the new validator means it may overwrite someone else's replacement.
        Assert.True(page.Address.Replaces);
        Assert.Equal(["Concurrent streams"], page.Reloaded!.Updated);
        Assert.Equal(["Name", "Address"], page.Reloaded.Kept);
        Assert.Equal(["Name", "Address"], page.Reloaded.Overwrites);
        await page.SaveAsync();
        Assert.Equal("""{"name":"Mine","playlist":{"url":"https://example.test/new"}}""", Sent(bench, 1));
        Assert.Equal("\"s1-9\"", bench.Server.Calls(Patch)[1].IfMatch);
        Assert.Null(page.Reloaded);
    });

    // --- Refreshing --------------------------------------------------------------------------

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RefreshFollowsTheListedConfigurationWithoutMovingEitherForm(bool configured) => Run(async () =>
    {
        const string guideRefresh = "POST /guide-sources/g1/refresh";
        using var bench = Bench(("config_present", !configured));
        bench.Server.Guides = [AdminTvSourcesServer.Guide("g1", ("config_present", !configured))];
        var source = await bench.OpenSourceAsync();
        var guide = await bench.OpenGuideAsync();
        Assert.Equal(!configured, source.CanRefresh);
        Assert.Equal(!configured, guide.CanRefresh);
        bench.Server.Sources = [AdminTvSourcesServer.Source("s1", ("config_present", configured), ("etag", "\"s1-2\""), ("updated_at", "2026-11-14T11:00:00Z"))];
        bench.Server.Guides = [AdminTvSourcesServer.Guide("g1", ("config_present", configured), ("etag", "\"g1-2\""), ("updated_at", "2026-11-14T11:00:00Z"))];
        await bench.Store.Sources.ReadAgainAsync();
        await bench.Store.Guides.ReadAgainAsync();
        Assert.Equal("\"s1-1\"", source.Record!.Etag);
        Assert.Equal("\"g1-1\"", guide.Record!.Etag);
        Assert.Equal(configured, source.CanRefresh);
        Assert.Equal(configured, guide.CanRefresh);
        bench.Server.On(Refresh, AdminTvSourcesServer.Job("succeeded"));
        bench.Server.On(guideRefresh, AdminTvSourcesServer.Job("succeeded"));
        await source.RefreshAsync();
        await guide.RefreshAsync();
        Assert.Equal(configured ? 1 : 0, bench.Server.Calls(Refresh).Count);
        Assert.Equal(configured ? 1 : 0, bench.Server.Calls(guideRefresh).Count);
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RefreshesKeepOverwriteWarningsUntilDiscard(bool conflict) => Run(async () =>
    {
        using var bench = Bench();
        bench.Server.On(Refresh, AdminTvSourcesServer.Job("succeeded"));
        var page = await bench.OpenSourceAsync();
        page.SetName("Mine");
        bench.Server.Sources = [AdminTvSourcesServer.Source("s1", ("etag", "\"s1-2\""), ("name", "Theirs"))];
        if (conflict)
        {
            bench.Server.On(Patch, _ => AdminTvSourcesServer.Problem(412, "precondition_failed", "Changed."));
            await page.SaveAsync();
            Assert.True(page.HasConflict);
            page.AskDelete();
            Assert.Null(page.AskingDelete);
        }
        await page.RefreshAsync();
        if (conflict) await page.ReloadAsync();
        Assert.Equal(["Name"], page.Reloaded!.Overwrites);
        bench.Server.Sources = [AdminTvSourcesServer.Source("s1", ("etag", "\"s1-3\""), ("name", "Theirs"), ("stream_limit", 4))];
        await page.RefreshAsync();
        Assert.Equal(["Name"], page.Reloaded.Overwrites);
        Assert.Equal(["Concurrent streams"], page.Reloaded.Updated);
        Assert.Equal("Mine", page.Draft!.Name);
        page.Discard();
        Assert.Null(page.Reloaded);
        Assert.Equal("Theirs", page.Draft.Name);
    });

    [Fact]
    public void ADelayedRefreshCannotMoveAReplacementAddressToAnotherValidator() => Run(async () =>
    {
        using var bench = Bench();
        bench.Server.On(Refresh, AdminTvSourcesServer.Job("succeeded"));
        var page = await bench.OpenSourceAsync();
        var held = bench.Server.Hold(Get);
        var refresh = page.RefreshAsync();
        await UntilAsync(() => bench.Server.Calls(Get).Count == 2, "the status read");
        page.SetAddress(new(AdminTvAddressMode.Url, "https://example.test/mine"));
        var changed = AdminTvSourcesServer.Source("s1", ("etag", "\"s1-2\""), ("address_origin", "https://other.test"));
        held.SetResult(AdminTvSourcesServer.Json(changed));
        await refresh;
        Assert.True(page.HasConflict);
        Assert.False(page.CanSave);
        Assert.False(page.CanTest);
        await page.SaveAsync();
        Assert.Empty(bench.Server.Calls(Patch));
        bench.Server.On(Get, changed);
        await page.ReloadAsync();
        Assert.True(page.CanSave);
        Assert.Equal(["Address"], page.Reloaded!.Overwrites);
        Assert.Equal("https://example.test/mine", page.Address.Value);
    });

    [Theory]
    [InlineData("\"s1-1\"", 9)]
    [InlineData("\"s1-2\"", 6)]
    public void ARefreshCannotCarryARenumberApprovalToAnotherLineupOrValidator(string etag, int count) => Run(async () =>
    {
        using var bench = Bench();
        bench.Server.On(Refresh, AdminTvSourcesServer.Job("succeeded"));
        var page = await bench.OpenSourceAsync();
        var held = bench.Server.Hold(Get);
        var refresh = page.RefreshAsync();
        await UntilAsync(() => bench.Server.Calls(Get).Count == 2, "the status read");
        page.SetNumberMode("list_order");
        await page.SaveAsync();
        Assert.True(page.AskingSave is { Kind: AdminTvSaveQuestionKind.Renumber, Count: 6 });

        var changed = AdminTvSourcesServer.Source("s1", ("etag", etag), ("channel_count", count), ("updated_at", "2026-11-14T11:00:00Z"));
        bench.Server.Sources = [changed];
        held.SetResult(AdminTvSourcesServer.Json(changed));
        await refresh;
        Assert.Null(page.AskingSave);
        await page.ConfirmSaveAsync();
        Assert.Empty(bench.Server.Calls(Patch));
        Assert.True(page.IsDirty);
        await page.SaveAsync();
        Assert.Equal(AdminTvSaveQuestionKind.Renumber, page.AskingSave?.Kind);
        Assert.Equal(count, page.AskingSave!.Count);
    });

    [Fact]
    public void ABackgroundAddressConflictDismissesAnOpenSaveQuestion() => Run(async () =>
    {
        using var bench = Bench();
        bench.Server.On(Refresh, AdminTvSourcesServer.Job("succeeded"));
        var page = await bench.OpenSourceAsync();
        var held = bench.Server.Hold(Get);
        var refresh = page.RefreshAsync();
        await UntilAsync(() => bench.Server.Calls(Get).Count == 2, "the status read");
        page.SetAddress(new(AdminTvAddressMode.Url, "https://example.test/mine"));
        page.SetNumberMode("list_order");
        await page.SaveAsync();
        Assert.Equal(AdminTvSaveQuestionKind.Renumber, page.AskingSave?.Kind);
        var dismissed = false;
        page.Changed += () => dismissed |= page.HasConflict && page.AskingSave == null;
        held.SetResult(AdminTvSourcesServer.Json(AdminTvSourcesServer.Source("s1", ("etag", "\"s1-2\""))));
        await refresh;
        Assert.True(dismissed);
        Assert.Null(page.AskingSave);
        Assert.True(page.IsDirty);
        await page.ConfirmSaveAsync();
        Assert.Empty(bench.Server.Calls(Patch));
    });

    [Fact]
    public void ARefreshCarriesTheFormOverToWhatItBrought() => Run(async () =>
    {
        using var bench = Bench();
        bench.Server.On(Refresh, AdminTvSourcesServer.Job("succeeded", ("refresh", AdminTvSourcesServer.Parse("""{"added":2,"updated":0,"unchanged":6,"absent":0,"removed":0,"rejected":[]}"""))));
        var page = await bench.OpenSourceAsync();
        page.SetName("Mine");
        bench.Server.Sources = [AdminTvSourcesServer.Source("s1", ("etag", "\"s1-2\""), ("channel_count", 8), ("refresh_interval_seconds", 900), ("updated_at", "2026-11-14T11:00:00Z"))];
        await page.RefreshAsync();
        Assert.True(page.Refresh.AddedChannels);
        Assert.Equal("Refresh complete: 2 added, 0 updated, 6 unchanged, 0 unlisted.", Assert.Single(page.RefreshLines).Text);
        Assert.Equal(8, page.Record!.ChannelCount);
        // An untouched field takes the newer value, so that it is not written back.
        Assert.Equal(("Mine", 900L), (page.Draft!.Name, page.Draft.RefreshSeconds));
        Assert.Equal(["Refresh interval"], page.Reloaded!.Updated);
        TakesWrites(bench);
        await page.SaveAsync();
        Assert.Equal("""{"name":"Mine"}""", Sent(bench));
    });

    [Fact]
    public void AReadThatBeganBeforeASaveIsDropped() => Run(async () =>
    {
        using var bench = Bench();
        TakesWrites(bench);
        bench.Server.On(Refresh, AdminTvSourcesServer.Job("succeeded"));
        var page = await bench.OpenSourceAsync();
        var held = bench.Server.Hold(Get);
        var refresh = page.RefreshAsync();
        await UntilAsync(() => bench.Server.Calls(Get).Count == 2, "the read after the refresh");
        page.SetName("Mine");
        await page.SaveAsync();
        held.SetResult(AdminTvSourcesServer.Json(AdminTvSourcesServer.Source()));
        await refresh;
        Assert.Equal(("Mine", "\"s1-2\""), (page.Record!.Name, page.Record.Etag));
        Assert.Equal("Mine", page.Draft!.Name);
        Assert.False(page.IsDirty);
        Assert.Null(page.Reloaded);
    });

    [Fact]
    public void WhenTheStatusCannotBeReadAfterARefreshOnlyThatIsTriedAgain() => Run(async () =>
    {
        using var bench = Bench(("status", "held"), ("status_code", "rekeyed"), ("held", AdminTvSourcesServer.Parse("""{"absent":6,"listed":6,"new":6,"since":"2026-11-14T10:00:00Z"}""")));
        bench.Server.On(Refresh, AdminTvSourcesServer.Job("succeeded", ("forced", true)));
        var page = await bench.OpenSourceAsync();
        Assert.StartsWith("All channels were replaced (6 unlisted, 6 new).", page.HeldText);
        page.AskHeld();
        Assert.True(page.AskingHeld is { Destructive: true });
        Assert.EndsWith("custom settings, and guide mappings.", page.AskingHeld!.Description);
        page.CloseHeld();
        Assert.Empty(bench.Server.Writes);
        page.AskHeld();
        bench.Server.On(Get, _ => AdminTvSourcesServer.Problem(503, "unavailable", "Later."));
        await page.ConfirmHeldAsync();
        Assert.Null(page.AskingHeld);
        Assert.Equal("force=true", Assert.Single(bench.Server.Calls(Refresh)).Query);
        Assert.True(page.Refresh.ReadFailed);
        bench.Server.Routes.TryRemove(Get, out _);
        bench.Server.Sources = [AdminTvSourcesServer.Source("s1", ("etag", "\"s1-2\""))];
        await page.ReadStatusAgainAsync();
        Assert.False(page.Refresh.ReadFailed);
        Assert.Single(bench.Server.Calls(Refresh));
        Assert.Null(page.Held);
    });

    [Fact]
    public void ApplyingAHoldUsesTheListedRemovalWindowAndRequiresFreshConsentWhenItChanges() => Run(async () =>
    {
        using var bench = Bench(("config_present", false));
        var page = await bench.OpenSourceAsync();
        Assert.False(page.CanRefresh);
        var listed = AdminTvSourcesServer.Source("s1", ("etag", "\"s1-2\""), ("updated_at", "2026-11-14T11:00:00Z"),
            ("remove_unlisted_after_days", 0), ("status", "held"), ("status_code", "shrank"),
            ("held", AdminTvSourcesServer.Parse("""{"absent":5,"listed":1,"new":0,"since":"2026-11-14T11:00:00Z"}""")));
        bench.Server.Sources = [listed];
        await bench.Store.Sources.ReadAgainAsync();
        page.AskHeld();
        Assert.Contains("5 of 6 channels", page.AskingHeld!.Description);
        Assert.Contains("At 0 days, the next refresh", page.AskingHeld.Description);
        Assert.Equal("7", page.Draft!.RemoveDays);
        Assert.Equal("\"s1-1\"", page.Record!.Etag);

        listed["remove_unlisted_after_days"] = 14;
        listed["etag"] = "\"s1-3\"";
        await bench.Store.Sources.ReadAgainAsync();
        await page.ConfirmHeldAsync();
        Assert.Empty(bench.Server.Calls(Refresh));
        Assert.Null(page.AskingHeld);
        page.AskHeld();
        Assert.Equal(AdminTvSourceHealth.HeldQuestion(page.Held!, 14), page.AskingHeld);
    });

    [Fact]
    public void ARejectedRemovalPolicyCannotBeAppliedWhileTheListIsStale() => Run(async () =>
    {
        using var bench = Bench(("status", "held"), ("status_code", "shrank"),
            ("held", AdminTvSourcesServer.Parse("""{"absent":5,"listed":1,"new":0,"since":"2026-11-14T10:00:00Z"}""")));
        var page = await bench.OpenSourceAsync();
        page.SetName("Mine");
        page.AskHeld();
        Assert.Equal(AdminTvSourceHealth.HeldQuestion(page.Held!, 7), page.AskingHeld);
        AdminTvSourcesServer.With(bench.Server.Sources[0], ("etag", "\"s1-2\""), ("updated_at", "2026-11-14T11:00:00Z"), ("remove_unlisted_after_days", 0));
        bench.Server.On(Patch, _ => AdminTvSourcesServer.Problem(412, "precondition_failed", "Changed."));
        bench.Server.On("GET /sources", _ => AdminTvSourcesServer.Problem(503, "unavailable", "Later."));
        await page.SaveAsync();
        await UntilAsync(() => bench.Store.Sources.Error != null, "the failed list read");
        Assert.True(page.HasConflict);
        Assert.False(page.CanApplyHeld);
        Assert.Null(page.AskingHeld);
        await page.ConfirmHeldAsync();
        page.AskHeld();
        Assert.Null(page.AskingHeld);
        await page.ConfirmHeldAsync();
        Assert.Empty(bench.Server.Calls(Refresh));

        bench.Server.Routes.TryRemove("GET /sources", out _);
        await bench.Store.Sources.ReadAgainAsync();
        Assert.True(page.HasConflict);
        Assert.True(page.CanApplyHeld);
        page.AskHeld();
        Assert.Equal(AdminTvSourceHealth.HeldQuestion(page.Held!, 0), page.AskingHeld);
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ADiscardedRefreshDetailInvalidatesTheListedRemovalPolicy(bool replacingAddress) => Run(async () =>
    {
        using var bench = Bench();
        var page = await bench.OpenSourceAsync();
        bench.Server.Sources = [AdminTvSourcesServer.Source("s1", ("etag", "\"s1-2\""), ("updated_at", "2026-11-14T11:00:00Z"),
            ("status", "held"), ("status_code", "shrank"), ("held", AdminTvSourcesServer.Parse("""{"absent":5,"listed":1,"new":0,"since":"2026-11-14T11:00:00Z"}""")))];
        if (replacingAddress)
        {
            page.SetAddress(new(AdminTvAddressMode.Url, "https://example.test/mine"));
            await bench.Store.Sources.ReadAgainAsync();
        }
        else
        {
            page.SetName("Mine");
            bench.Server.On(Patch, _ => AdminTvSourcesServer.Problem(412, "precondition_failed", "Changed."));
            await page.SaveAsync();
            Assert.True(page.HasConflict);
        }
        await UntilAsync(() => page.Status?.Etag == "\"s1-2\"", "the listed hold");
        Assert.True(page.CanApplyHeld);
        Assert.Equal(7, page.Status!.RemoveUnlistedAfterDays);

        AdminTvSourcesServer.With(bench.Server.Sources[0], ("etag", "\"s1-3\""), ("updated_at", "2026-11-14T12:00:00Z"), ("remove_unlisted_after_days", 0));
        bench.Server.On(Refresh, AdminTvSourcesServer.Job("succeeded", ("held", AdminTvSourcesServer.Parse("""{"code":"shrank","from":6,"to":1,"absent":5,"new":0}"""))));
        bench.Server.On("GET /sources", _ => AdminTvSourcesServer.Problem(503, "unavailable", "Later."));
        await page.RefreshAsync();
        await UntilAsync(() => bench.Store.Sources.Error != null, "the failed list read");
        Assert.True(page.HasConflict);
        Assert.Equal("\"s1-2\"", page.Status!.Etag);
        Assert.False(page.CanApplyHeld);
        page.AskHeld();
        Assert.Null(page.AskingHeld);
        await page.ConfirmHeldAsync();
        Assert.Empty(Assert.Single(bench.Server.Calls(Refresh)).Query);

        await page.ReloadAsync();
        page.AskHeld();
        Assert.Equal(AdminTvSourceHealth.HeldQuestion(page.Held!, 0), page.AskingHeld);
    });

    [Fact]
    public void AHoldThatEndsEndsItsQuestion() => Run(async () =>
    {
        using var bench = Bench(("status", "held"), ("status_code", "shrank"), ("held", AdminTvSourcesServer.Parse("""{"absent":5,"listed":1,"new":0,"since":"2026-11-14T10:00:00Z"}""")));
        var page = await bench.OpenSourceAsync();
        page.AskHeld();
        Assert.NotNull(page.AskingHeld);
        // The list says that a scheduled refresh went well.
        bench.Server.Sources = [AdminTvSourcesServer.Source("s1", ("last_refresh_at", "2026-11-14T11:00:00Z"))];
        await bench.Store.Sources.ReadAgainAsync();
        await UntilAsync(() => page.AskingHeld == null, "the question to close");
        Assert.True(page.Status is { Status: "ok" });
        bench.Server.Sources = [AdminTvSourcesServer.Source("s1", ("last_refresh_at", "2026-11-14T11:30:00Z"), ("status", "held"), ("status_code", "shrank"), ("held", AdminTvSourcesServer.Parse("""{"absent":5,"listed":1,"new":0,"since":"2026-11-14T11:30:00Z"}""")))];
        await bench.Store.Sources.ReadAgainAsync();
        await UntilAsync(() => page.Held != null, "the next hold");
        Assert.Null(page.AskingHeld);
    });

    [Fact]
    public void ANewAddressIsFollowedThroughTheListForTheServerRefreshesByItself() => Run(async () =>
    {
        using var bench = Bench(("refresh_interval_seconds", 0));
        TakesWrites(bench);
        var page = await bench.OpenSourceAsync();
        page.SetAddress(new(AdminTvAddressMode.Url, "https://example.test/new"));
        await page.SaveAsync();
        Assert.StartsWith("Waiting to refresh the new address.", page.StatusNotice);
        Assert.Empty(bench.Server.Calls(Refresh));
        // The same record under the same validator, read by the server since.
        bench.Server.Sources = [AdminTvSourcesServer.With((JsonObject)bench.Server.Sources[0].DeepClone(), ("status", "failed"), ("status_code", "denied"), ("channel_count", 9))];
        await bench.Store.Sources.ReadAgainAsync();
        await UntilAsync(() => page.StatusNotice == null, "the result");
        Assert.True(page.Record is { IsFailed: true, ChannelCount: 9 });
    });

    [Fact]
    public void ASourceJustAddedIsRefreshedByItselfAndOneThatWasReadIsNot() => Run(async () =>
    {
        using var bench = Bench(("status", "never_refreshed"), ("channel_count", 0), ("last_refresh_at", null), ("enabled", false));
        bench.Server.On(Refresh, _ =>
        {
            bench.Server.Sources = [AdminTvSourcesServer.Source("s1", ("etag", "\"s1-2\""), ("enabled", false))];
            return AdminTvSourcesServer.Json(AdminTvSourcesServer.Job("succeeded"));
        });
        var plain = await bench.OpenSourceAsync();
        Assert.True(plain.IsReview);
        Assert.Equal("Review channels", plain.RefreshLabel);
        Assert.StartsWith("Source is disabled and hasn\u2019t been refreshed yet.", plain.Subtitle);
        await RestAsync();
        Assert.Empty(bench.Server.Calls(Refresh));
        plain.Dispose();
        var added = await bench.OpenSourceAsync(justAdded: true);
        await UntilAsync(() => added is { ShouldMatchNow: true }, "its channels to be there");
        Assert.Single(bench.Server.Calls(Refresh));
        Assert.Equal("Refresh now", added.RefreshLabel);
    });

    // --- Switch, test and delete ---------------------------------------------------------------------

    [Fact]
    public void TurningItOnAsksAndSaysSo() => Run(async () =>
    {
        using var bench = Bench(("enabled", false));
        TakesWrites(bench);
        var page = await bench.OpenSourceAsync();
        page.AskSwitch(true);
        Assert.StartsWith("2 enabled channels will appear", page.AskingSwitch!.Question.Description);
        await page.ConfirmSwitchAsync();
        Assert.Equal("""{"enabled":true}""", Sent(bench));
        Assert.True(page.Record!.Enabled);
        Assert.Null(page.AskingSwitch);
        Assert.Equal("Enabled Harbour list", bench.Toasts[0].Message);
        await UntilAsync(() => bench.Server.Calls("GET /channels").Count == 1, "the check of shared numbers");
        // Nothing of the form was written with it.
        page.SetName("Mine");
        page.AskSwitch(false);
        await page.ConfirmSwitchAsync();
        Assert.Equal("""{"enabled":false}""", Sent(bench, 1));
        Assert.True(page.IsDirty);
    });

    [Fact]
    public void ATestAnswersForTheAddressThatWasStoredWhenItBegan() => Run(async () =>
    {
        using var bench = Bench();
        TakesWrites(bench);
        var held = bench.Server.Hold("POST /sources/s1/test");
        var page = await bench.OpenSourceAsync();
        var test = page.TestAsync();
        Assert.Equal("Testing", page.TestLabel);
        page.SetAddress(new(AdminTvAddressMode.Url, "https://example.test/new"));
        await page.SaveAsync();
        held.SetResult(AdminTvSourcesServer.Json(AdminTvSourcesServer.Parse("""{"ok":true,"channel_count":3,"capacity":0,"rejected":[]}""")));
        await test;
        Assert.Null(page.Tested);
        Assert.False(page.IsTesting);
        bench.Server.On("POST /sources/s1/test", AdminTvSourcesServer.Parse("""{"ok":false,"failure":"no_channels","channel_count":0,"capacity":0,"rejected":[{"reason":"stored_file","count":2}]}"""));
        await page.TestAsync();
        Assert.True(page.Tested is { Ok: false });
        Assert.Equal(["2 movies and episodes skipped"], page.Tested!.Rejected);
    });

    [Fact]
    public void StoredAddressTestResultsDoNotSurviveAReplacementOrRemoteEdit() => Run(async () =>
    {
        using var bench = Bench();
        TakesWrites(bench);
        const string test = "POST /sources/s1/test";
        var page = await bench.OpenSourceAsync();
        bench.Server.On(test, _ => AdminTvSourcesServer.Problem(503, "unavailable", "Later."));
        await page.TestAsync();
        Assert.NotNull(page.TestError);
        page.SetAddress(new(AdminTvAddressMode.Url, "https://example.test/new"));
        await page.SaveAsync();
        Assert.Null(page.TestError);
        var held = bench.Server.Hold(test);
        var pending = page.TestAsync();
        bench.Server.Sources = [AdminTvSourcesServer.Source("s1", ("etag", "\"s1-3\""))];
        await page.ReloadAsync();
        held.SetResult(AdminTvSourcesServer.Json(new() { ["ok"] = true }));
        await pending;
        Assert.Null(page.Tested);
        Assert.Null(page.TestError);
    });

    [Fact]
    public void AConflictBlocksTestsWhileTheListRereadIsPendingOrFailed() => Run(async () =>
    {
        using var bench = Bench();
        const string test = "POST /sources/s1/test";
        var page = await bench.OpenSourceAsync();
        var list = bench.Server.Hold("GET /sources");
        bench.Server.On(Patch, _ => AdminTvSourcesServer.Problem(412, "precondition_failed", "Changed."));
        bench.Server.On(test, new JsonObject { ["ok"] = true });
        bench.Server.Sources = [AdminTvSourcesServer.Source("s1", ("etag", "\"s1-2\""), ("updated_at", "2026-11-14T11:00:00Z"))];
        page.SetName("Mine");
        await page.SaveAsync();
        Assert.True(page.HasConflict);
        Assert.True(bench.Store.Sources.IsReading);
        Assert.False(page.CanTest);
        await page.TestAsync();
        list.SetResult(AdminTvSourcesServer.Problem(503, "unavailable", "Later."));
        await UntilAsync(() => bench.Store.Sources.Error != null, "the failed list read");
        Assert.False(page.CanTest);
        await page.TestAsync();
        Assert.Empty(bench.Server.Calls(test));

        bench.Server.Routes.TryRemove("GET /sources", out _);
        await bench.Store.Sources.ReadAgainAsync();
        Assert.True(page.CanTest);
        await page.TestAsync();
        Assert.True(page.Tested is { Ok: true });
        Assert.True(page.HasConflict);
        Assert.Equal("\"s1-1\"", page.Record!.Etag);
        Assert.Equal("Mine", page.Draft!.Name);
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ATestCannotPublishAnUnverifiedAddressBeforeTheNextPoll(bool readFails) => Run(async () =>
    {
        using var bench = Bench();
        var page = await bench.OpenSourceAsync();
        bench.Server.Sources = [AdminTvSourcesServer.Source("s1", ("etag", "\"s1-2\""), ("updated_at", "2026-11-14T11:00:00Z"), ("address_origin", "https://other.test"))];
        bench.Server.On("POST /sources/s1/test", new JsonObject { ["ok"] = true });
        var detail = bench.Server.Hold(Get);
        var testing = page.TestAsync();
        await UntilAsync(() => bench.Server.Calls(Get).Count == 2, "verification after testing");
        Assert.True(page.IsTesting);
        Assert.Null(page.Tested);
        detail.SetResult(readFails ? AdminTvSourcesServer.Problem(503, "unavailable", "Later.") : AdminTvSourcesServer.Json(bench.Server.Sources[0]));
        await testing;
        Assert.False(page.IsTesting);
        Assert.Null(page.Tested);
        Assert.Equal("\"s1-1\"", page.Record!.Etag);
        if (readFails) Assert.Contains("verify", page.TestError!);
        else await UntilAsync(() => page.Status?.AddressOrigin == "https://other.test", "the replacement address");
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AConflictAndVerificationInvalidateBothAddressesInEitherOrder(bool conflictFirst) => Run(async () =>
    {
        using var bench = Bench();
        const string test = "POST /sources/s1/test";
        var page = await bench.OpenSourceAsync();
        page.SetName("Mine");
        bench.Server.Sources = [AdminTvSourcesServer.Source("s1", ("etag", "\"s1-2\""), ("updated_at", "2026-11-14T11:00:00Z"))];
        await bench.Store.Sources.ReadAgainAsync();
        var patch = bench.Server.Hold(Patch);
        var saving = page.SaveAsync();
        await UntilAsync(() => bench.Server.Calls(Patch).Count == 1, "the pending edit");
        Assert.Equal("\"s1-1\"", bench.Server.Calls(Patch)[0].IfMatch);

        bench.Server.Sources = [AdminTvSourcesServer.Source("s1", ("etag", "\"s1-3\""), ("updated_at", "2026-11-14T12:00:00Z"))];
        bench.Server.On(test, new JsonObject { ["ok"] = true });
        bench.Server.On("GET /sources", _ => AdminTvSourcesServer.Problem(503, "unavailable", "Later."));
        var detail = bench.Server.Hold(Get);
        var testing = page.TestAsync();
        await UntilAsync(() => bench.Server.Calls(Get).Count == 2, "the pending verification");
        foreach (var conflict in new[] { conflictFirst, !conflictFirst })
        {
            var answers = bench.Store.Sources.Answers;
            if (conflict)
            {
                patch.SetResult(AdminTvSourcesServer.Problem(412, "precondition_failed", "Changed."));
                await saving;
            }
            else
            {
                detail.SetResult(AdminTvSourcesServer.Json(bench.Server.Sources[0]));
                await testing;
            }
            await UntilAsync(() => bench.Store.Sources.Answers > answers && bench.Store.Sources.Error != null, "the failed list read");
            Assert.False(page.CanTest);
        }
        Assert.Null(page.Tested);
        Assert.False(page.IsTesting);
        Assert.True(page.HasConflict);
        Assert.Equal("\"s1-2\"", page.Status!.Etag);
        Assert.False(page.CanTest);
        await page.TestAsync();
        Assert.Single(bench.Server.Calls(test));

        bench.Server.Routes.TryRemove("GET /sources", out _);
        await bench.Store.Sources.ReadAgainAsync();
        Assert.True(page.CanTest);
        Assert.Equal("Mine", page.Draft!.Name);
    });

    [Fact]
    public void AVerificationNotFoundBlocksTestingUntilTheDetailIsReadAgain() => Run(async () =>
    {
        using var bench = Bench();
        const string test = "POST /sources/s1/test";
        var page = await bench.OpenSourceAsync();
        var held = bench.Server.Hold(test);
        var testing = page.TestAsync();
        await UntilAsync(() => bench.Server.Calls(test).Count == 1, "the connection test");
        bench.Server.Sources = [];
        held.SetResult(AdminTvSourcesServer.Json(new() { ["ok"] = true }));
        await testing;
        await UntilAsync(() => bench.Store.Sources.Value is { Count: 0 }, "the updated list");
        Assert.Null(page.Tested);
        Assert.Equal("Source not found", page.TestError);
        Assert.False(page.CanTest);
        await page.TestAsync();
        Assert.Single(bench.Server.Calls(test));

        bench.Server.Sources = [AdminTvSourcesServer.Source()];
        await bench.Store.Sources.ReadAgainAsync();
        Assert.False(page.CanTest);
        await page.ReloadAsync();
        Assert.True(page.CanTest);
        Assert.Null(page.TestError);
    });

    [Theory]
    [InlineData("refresh")]
    [InlineData("section")]
    [InlineData("reload")]
    public void AMissingDetailClearsPreviousTestsWithoutDiscardingTheDraft(string read) => Run(async () =>
    {
        using var bench = Bench();
        const string test = "POST /sources/s1/test";
        bench.Server.On(test, new JsonObject { ["ok"] = true });
        bench.Server.On(Refresh, AdminTvSourcesServer.Job("succeeded"));
        var page = await bench.OpenSourceAsync();
        page.SetName("Mine");
        await page.TestAsync();
        Assert.NotNull(page.Tested);
        bench.Server.Sources = [];
        if (read == "reload") await page.ReloadAsync();
        else
        {
            if (read == "section") await page.SectionWroteAsync();
            else
            {
                await page.RefreshAsync();
                Assert.True(page.Refresh.ReadFailed);
            }
            await UntilAsync(() => bench.Store.Sources.Value is { Count: 0 }, "the empty list");
        }
        Assert.Null(page.Tested);
        Assert.Equal("Source not found", page.TestError);
        Assert.False(page.CanTest);
        await page.TestAsync();
        Assert.Single(bench.Server.Calls(test));
        Assert.Equal("Mine", page.Draft!.Name);

        bench.Server.Sources = [AdminTvSourcesServer.Source()];
        await page.ReloadAsync();
        Assert.True(page.CanTest);
        Assert.Null(page.Tested);
        Assert.Null(page.TestError);
    });

    [Fact]
    public void ADiscardedRefreshDetailCannotRestoreTestingOfAMissingListedAddress() => Run(async () =>
    {
        using var bench = Bench();
        const string test = "POST /sources/s1/test";
        var page = await bench.OpenSourceAsync();
        page.SetName("Mine");
        bench.Server.Sources = [AdminTvSourcesServer.Source("s1", ("etag", "\"s1-2\""), ("updated_at", "2026-11-14T11:00:00Z"))];
        bench.Server.On(Patch, _ => AdminTvSourcesServer.Problem(412, "precondition_failed", "Changed."));
        await page.SaveAsync();
        await UntilAsync(() => page.Status?.Etag == "\"s1-2\"", "the listed replacement");
        Assert.True(page.HasConflict);
        Assert.True(page.CanTest);

        bench.Server.On(test, new JsonObject { ["ok"] = true });
        bench.Server.On("GET /sources", _ => AdminTvSourcesServer.Problem(503, "unavailable", "Later."));
        bench.Server.Sources = [];
        await page.TestAsync();
        await UntilAsync(() => bench.Store.Sources.Error != null, "the failed list read");
        Assert.False(page.CanTest);
        bench.Server.Sources = [AdminTvSourcesServer.Source("s1", ("etag", "\"s1-3\""), ("updated_at", "2026-11-14T12:00:00Z"))];
        bench.Server.On(Refresh, AdminTvSourcesServer.Job("succeeded"));
        await page.RefreshAsync();
        Assert.Single(bench.Server.Calls(Refresh));
        Assert.Equal("\"s1-2\"", page.Status!.Etag);
        Assert.False(page.CanTest);
        await page.TestAsync();
        Assert.Single(bench.Server.Calls(test));

        await page.ReloadAsync();
        Assert.Equal("\"s1-3\"", page.Status!.Etag);
        Assert.True(page.CanTest);
        Assert.Equal("Mine", page.Draft!.Name);
    });

    [Fact]
    public void ATestShowsTheListedAddressBeforeItsFirstRefreshWithoutRebasingTheForm() => Run(async () =>
    {
        using var bench = Bench(("enabled", false));
        var page = await bench.OpenSourceAsync();
        page.SetName("Mine");
        bench.Server.Sources = [AdminTvSourcesServer.Source("s1", ("enabled", false), ("etag", "\"s1-2\""), ("address_origin", "https://other.test"),
            ("updated_at", "2026-11-14T11:00:00Z"), ("status", "never_refreshed"), ("last_refresh_at", null))];
        await bench.Store.Sources.ReadAgainAsync();
        bench.Server.On("POST /sources/s1/test", new JsonObject { ["ok"] = true });
        await page.TestAsync();
        Assert.True(page.Tested is { Ok: true });
        Assert.Equal("https://other.test", page.Status!.AddressOrigin);
        Assert.Equal("https://other.test", page.StatusFacts[^1].Lines[0].Text);
        Assert.Equal("\"s1-1\"", page.Record!.Etag);
        Assert.Equal("Mine", page.Draft!.Name);
    });

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void AListPollOrConflictInvalidatesStoredAddressTestsWithoutRebasing(bool conflict, bool pending) => Run(async () =>
    {
        using var bench = Bench();
        const string test = "POST /sources/s1/test";
        var page = await bench.OpenSourceAsync();
        page.SetName("Mine");
        var held = bench.Server.Hold(test);
        var testing = page.TestAsync();
        await UntilAsync(() => bench.Server.Calls(test).Count == 1, "the connection test");
        if (!pending)
        {
            held.SetResult(AdminTvSourcesServer.Json(new() { ["ok"] = true }));
            await testing;
            Assert.NotNull(page.Tested);
        }
        if (conflict)
        {
            bench.Server.On(Patch, _ => AdminTvSourcesServer.Problem(412, "precondition_failed", "Changed."));
            await page.SaveAsync();
            Assert.True(page.HasConflict);
            Assert.Null(page.Tested);
        }
        bench.Server.Sources = [AdminTvSourcesServer.Source("s1", ("etag", "\"s1-2\""), ("address_origin", "https://other.test"),
            ("updated_at", "2026-11-14T11:00:00Z"), ("last_refresh_at", "2026-11-14T11:05:00Z"))];
        if (conflict)
        {
            bench.Server.On(Refresh, AdminTvSourcesServer.Job("succeeded"));
            await page.RefreshAsync();
        }
        await bench.Store.Sources.ReadAgainAsync();
        Assert.Equal("https://other.test", page.Status!.AddressOrigin);
        await UntilAsync(() => page.Tested == null, "the previous connection result to clear");
        if (pending)
        {
            held.SetResult(AdminTvSourcesServer.Problem(503, "unavailable", "Later."));
            await testing;
        }
        Assert.Null(page.Tested);
        Assert.Null(page.TestError);
        Assert.Equal("\"s1-1\"", page.Record!.Etag);
        Assert.Equal("Mine", page.Draft!.Name);
        Assert.Equal(conflict, page.HasConflict);
        // Seeing the same listed validator again must not discard a test of the new address.
        bench.Server.On(test, new JsonObject { ["ok"] = true });
        await page.TestAsync();
        await bench.Store.Sources.ReadAgainAsync();
        Assert.NotNull(page.Tested);
    });

    [Fact]
    public void DeleteCannotFollowARefreshToANewerRecordOrOverlapASave() => Run(async () =>
    {
        using var bench = Bench();
        var page = await bench.OpenSourceAsync();
        bench.Server.On(Refresh, AdminTvSourcesServer.Job("succeeded"));
        var held = bench.Server.Hold(Get);
        var refresh = page.RefreshAsync();
        await UntilAsync(() => bench.Server.Calls(Get).Count == 2, "the status read");
        page.AskDelete();
        Assert.NotNull(page.AskingDelete);
        held.SetResult(AdminTvSourcesServer.Json(AdminTvSourcesServer.Source("s1", ("etag", "\"s1-2\""), ("name", "Renamed"))));
        await refresh;
        Assert.Null(page.AskingDelete);
        await page.ConfirmDeleteAsync();
        var write = bench.Server.Hold(Patch);
        page.SetName("Mine");
        var save = page.SaveAsync();
        Assert.False(page.CanDelete);
        page.AskDelete();
        Assert.Null(page.AskingDelete);
        await page.ConfirmDeleteAsync();
        write.SetResult(AdminTvSourcesServer.Json(AdminTvSourcesServer.Source("s1", ("name", "Mine"))));
        await save;
        Assert.Empty(bench.Server.Calls("DELETE /sources/s1"));
    });

    [Fact]
    public void DeletingAsksAndAChangeElsewhereIsAConflict() => Run(async () =>
    {
        using var bench = Bench();
        var page = await bench.OpenSourceAsync();
        page.AskDelete();
        Assert.Equal("Delete Harbour list?", page.AskingDelete!.Title);
        Assert.Equal("Deletes its 6 channels along with favorites and collection memberships.", page.AskingDelete.Description);
        bench.Server.On("DELETE /sources/s1", _ => AdminTvSourcesServer.Problem(500, "internal", "Broken."));
        await page.ConfirmDeleteAsync();
        Assert.Equal("Broken.", page.DeleteError);
        bench.Server.On("DELETE /sources/s1", _ => AdminTvSourcesServer.Problem(412, "precondition_failed", "Changed."));
        await page.ConfirmDeleteAsync();
        Assert.Null(page.AskingDelete);
        Assert.True(page.HasConflict);
        Assert.False(page.CanTest);
        await page.TestAsync();
        Assert.Empty(bench.Server.Calls("POST /sources/s1/test"));
        await page.ReloadAsync();
        page.SetName("Mine");
        page.AskDelete();
        Assert.Null(page.DeleteError);
        bench.Server.On("DELETE /sources/s1", _ => new(HttpStatusCode.NoContent));
        await page.ConfirmDeleteAsync();
        Assert.True(page.IsDeleted);
        // Edits of what is gone keep nobody here.
        Assert.False(page.RequiresLeaveConfirmation);
        Assert.Equal("Harbour list deleted", bench.Toasts[^1].Message);
    });

    [Fact]
    public void ARepeatingClipIsSaidOfItsSourceOnly() => Run(async () =>
    {
        using var bench = Bench();
        var streams = AdminTvSourcesServer.Watching(0);
        streams["ingests"] = new JsonArray();
        streams["resting"] = new JsonArray(AdminTvSourcesServer.Parse("""{"channel_id":"c","source_id":"s2","reason":"repeating_clip","until":"2026-11-14T12:30:00Z"}"""));
        bench.Server.Streams = streams;
        var page = await bench.OpenSourceAsync();
        await UntilAsync(() => bench.Store.Streams.Answered, "the streams");
        Assert.False(page.IsRepeatingClip);
        bench.Server.Streams["resting"]![0]!["source_id"] = "s1";
        await bench.Store.Streams.ReadAgainAsync();
        Assert.True(page.IsRepeatingClip);
    });

    [Fact]
    public void LeavingEndsEverythingAndComingBackStartsOver() => Run(async () =>
    {
        using var bench = Bench();
        var page = await bench.OpenSourceAsync();
        page.SetName("Mine");
        page.Suspend();
        Assert.Null(page.Record);
        Assert.False(page.IsDirty);
        await RestAsync();
        var calls = bench.Kit.Http.Requests.Count;
        bench.Time.Advance(TimeSpan.FromMinutes(5));
        await RestAsync();
        Assert.Equal(calls, bench.Kit.Http.Requests.Count);
        page.Open("s1");
        await UntilAsync(() => page.IsReady, "the source again");
        Assert.Equal("Harbour list", page.Draft!.Name);
    });

    // --- Who has access ---------------------------------------------------------------------------------

    [Fact]
    public void FailedAccessRefreshReplacesTheCollapsedPermissionSummary() => Run(async () =>
    {
        using var bench = Bench();
        var page = await bench.OpenSourceAsync();
        var reach = page.Reach!;
        await UntilAsync(() => !reach.IsLoading, "the access summary");
        Assert.StartsWith("Open to everyone", reach.Summary);
        bench.Server.On("GET /access/reach", _ => AdminTvSourcesServer.Problem(503, "unavailable", "Later."));
        await page.SectionWroteAsync();
        await UntilAsync(() => reach.Failed, "the failed access refresh");
        Assert.DoesNotContain("Open to everyone", reach.Summary);
        Assert.Contains("Try again", reach.Summary);
    });

    [Fact]
    public void WhoHasAccessIsNamedWithTheirPermissions() => Run(async () =>
    {
        using var bench = Bench();
        bench.Server.Reach = AdminTvSourcesServer.Parse("""
            {"mode":"restricted","channels":2,"items":[
             {"subject":{"kind":"group","name":"Family","group_id":"1"},"whole":true,"via":[{"kind":"source","source_id":"s1"},{"kind":"source_group","source_id":"s1","group":"News"}]},
             {"subject":{"kind":"profile","name":"Kim","user_name":"ana","child":true},"whole":false,"via":[{"kind":"collection","collection_id":"3"}]}],
             "page":{"has_more":true,"next_cursor":"more"}}
            """);
        bench.Server.On("GET /collections", _ => AdminTvSourcesServer.Items([AdminTvSourcesServer.Parse("""{"id":"3","name":"Kids"}""")]));
        var page = await bench.OpenSourceAsync();
        var reach = page.Reach!;
        await UntilAsync(() => !reach.IsLoading, "who has access");
        Assert.Equal("Selected groups, accounts, and profiles \u00B7 2 enabled channels", reach.Summary);
        Assert.Null(reach.EveryoneNotice);
        Assert.Equal([new AdminTvReachRow("Group: Family", "Full", "All channels in Harbour list, News in Harbour list"), new AdminTvReachRow("Kim (ana, child)", "Partial", "Collection: Kids")], reach.Rows);
        bench.Server.On("GET /access/reach", call => call.Query.Contains("cursor=more", StringComparison.Ordinal)
            ? AdminTvSourcesServer.Problem(500, "internal", "No.") : AdminTvSourcesServer.Json(bench.Server.Reach));
        await reach.ReadMoreAsync();
        Assert.True(reach is { MoreFailed: true, HasMore: true, MoreLabel: "Try again" });
        Assert.Equal(2, reach.Rows.Count);
        bench.Server.On("GET /access/reach", AdminTvSourcesServer.Parse("""{"mode":"restricted","channels":2,"items":[{"subject":{"kind":"user","name":"ben"},"whole":true,"via":[{"kind":"all"}]}],"page":{"has_more":false}}"""));
        await reach.ReadMoreAsync();
        Assert.Equal(new AdminTvReachRow("Account: ben", "Full", "All channels"), reach.Rows[2]);
        Assert.False(reach.HasMore);
    });

    [Theory]
    [InlineData("everyone", "Open to everyone \u00B7 3 enabled channels")]
    [InlineData("restricted", "Administrators only \u00B7 3 enabled channels")]
    public void WithoutPermissionsTheModeDecides(string mode, string summary) => Run(async () =>
    {
        using var bench = Bench();
        bench.Server.Reach["mode"] = mode;
        var page = await bench.OpenSourceAsync();
        await UntilAsync(() => !page.Reach!.IsLoading, "who has access");
        Assert.Equal(summary, page.Reach!.Summary);
        Assert.StartsWith("No explicit permissions set.", page.Reach.EmptyText);
        Assert.Equal(mode == "everyone", page.Reach.EveryoneNotice?.Any(part => part.Tag == "settings") == true);
    });

    // --- A guide source -----------------------------------------------------------------------------------

    [Fact]
    public void GuideAddressReplacementAlsoRequiresAnExplicitReload() => Run(async () =>
    {
        using var bench = Bench();
        var page = await bench.OpenGuideAsync();
        page.SetAddress(new(AdminTvAddressMode.File, "guide.xml"));
        bench.Server.Guides = [AdminTvSourcesServer.Guide("g1", ("etag", "\"g1-2\""))];
        await page.SectionWroteAsync();
        Assert.True(page.HasConflict);
        await page.SaveAsync();
        Assert.Empty(bench.Server.Calls("PATCH /guide-sources/g1"));
        await page.ReloadAsync();
        Assert.True(page.CanSave);
        Assert.Equal(["Address"], page.Reloaded!.Overwrites);
    });

    [Fact]
    public void AGuideSourceIsSwitchedAtOnceAndSaysWhatItLost() => Run(async () =>
    {
        using var bench = Bench();
        bench.Server.Guides = [AdminTvSourcesServer.Guide("g1", ("channels_lost", 1), ("channels_gained", 2))];
        bench.Server.On("PATCH /guide-sources/g1", call => AdminTvSourcesServer.Json(AdminTvSourcesServer.Guide("g1", [("etag", "\"g1-2\""), .. call.Body!.Select(pair => (pair.Key, pair.Value?.DeepClone()))])));
        var page = await bench.OpenGuideAsync();
        Assert.StartsWith("1 channel was missing from the latest guide.", page.StatusNotice);
        Assert.EndsWith("2 channels received listings.", page.StatusFacts.Single(fact => fact.Label == "Holds").Lines[0].Text);
        await page.SetEnabledAsync(false);
        Assert.False(page.Record!.Enabled);
        Assert.Equal("Disabled Harbour guide", bench.Toasts[0].Message);
        page.SetRefreshEvery(0);
        await page.SaveAsync();
        Assert.Equal("""{"refresh_interval_seconds":0}""", bench.Server.Calls("PATCH /guide-sources/g1")[1].Body!.ToJsonString());
        Assert.Equal("Source saved", bench.Toasts[1].Message);
        page.AskDelete();
        Assert.StartsWith("Removes its guide data.", page.AskingDelete!.Description);
    });

    [Fact]
    public void AnEmptyGuideDropsPendingPagesAndSearchesAndStartsFreshWhenRepopulated() => Run(async () =>
    {
        const string channels = "GET /guide-sources/g1/channels";
        using var bench = Bench();
        bench.Server.On(channels, _ => AdminTvSourcesServer.Items([new() { ["key"] = "old" }], "two"));
        var page = await bench.OpenGuideAsync();
        var list = page.Channels!;
        await UntilAsync(() => list.HasMore, "the first page");
        var held = bench.Server.Hold(channels);
        var more = list.ReadMoreAsync();
        await UntilAsync(() => bench.Server.Calls(channels).Count == 2, "the next page");
        list.SetTyped("old");
        bench.Server.Guides = [AdminTvSourcesServer.Guide("g1", ("channel_count", 0), ("last_refresh_at", "2026-11-14T11:00:00Z"))];
        await bench.Store.Guides.ReadAgainAsync();
        await UntilAsync(() => list.IsEmpty && !list.IsLoadingMore, "the empty guide");
        held.SetResult(AdminTvSourcesServer.Items([new() { ["key"] = "late" }]));
        await more;
        bench.Time.Advance(TimeSpan.FromSeconds(1));
        await list.ReadMoreAsync();
        await list.RetryAsync();
        Assert.Empty(list.Rows);
        Assert.False(list.HasMore || list.Failed || list.IsSearching);
        Assert.Equal(2, bench.Server.Calls(channels).Count);
        bench.Server.On(channels, _ => AdminTvSourcesServer.Items([new() { ["key"] = "new" }]));
        bench.Server.Guides = [AdminTvSourcesServer.Guide("g1", ("last_refresh_at", "2026-11-14T12:00:00Z"))];
        await bench.Store.Guides.ReadAgainAsync();
        await UntilAsync(() => list.Rows.Count == 1, "the fresh page");
        Assert.Equal("new", list.Rows[0].Key);
        Assert.Equal("limit=100", bench.Server.Calls(channels)[2].Query);
    });

    [Fact]
    public void TheChannelsOfAGuideAreSearchedByTheServerAndReadAgainAfterARefresh() => Run(async () =>
    {
        const string channels = "GET /guide-sources/g1/channels";
        using var bench = Bench();
        static JsonObject Channel(string key, string? name = null) => new() { ["key"] = key, ["display_names"] = name == null ? new JsonArray() : new JsonArray(name, "Alt") };
        bench.Server.On(channels, call => call.Query.Contains("cursor=two", StringComparison.Ordinal) ? AdminTvSourcesServer.Items([Channel("b.test")])
            : call.Query.Contains("q=sport", StringComparison.Ordinal) ? AdminTvSourcesServer.Items([Channel("sport.test", "Sport")]) : AdminTvSourcesServer.Items([Channel("a.test", "News")], "two"));
        var page = await bench.OpenGuideAsync();
        var list = page.Channels!;
        await UntilAsync(() => list.Rows.Count > 0, "the first page");
        Assert.Equal(new AdminTvGuideChannelRow("a.test", "News \u00B7 Alt"), Assert.Single(list.Rows));
        await list.ReadMoreAsync();
        Assert.Equal(["a.test", "b.test"], list.Rows.Select(row => row.Key));
        Assert.False(list.HasMore);

        // The server refreshed it by itself: as many pages as are shown are read again.
        var before = bench.Server.Calls(channels).Count;
        bench.Server.Guides = [AdminTvSourcesServer.Guide("g1", ("last_refresh_at", "2026-11-14T11:00:00Z"))];
        await bench.Store.Guides.ReadAgainAsync();
        await UntilAsync(() => bench.Server.Calls(channels).Count == before + 2, "the channels again");
        await RestAsync();
        Assert.Equal(2, list.Rows.Count);

        list.SetTyped("sp");
        list.SetTyped("sport");
        Assert.True(list.IsSearching);
        // What was found stays until the answer is in.
        Assert.Equal(2, list.Rows.Count);
        await bench.AdvanceUntilAsync(TimeSpan.FromMilliseconds(251), () => list.Rows.Count == 1, "what was found");
        Assert.Equal("sport.test", list.Rows[0].Key);
        Assert.DoesNotContain(bench.Server.Calls(channels), call => call.Query.EndsWith("q=sp", StringComparison.Ordinal));
    });

    /// <summary>A save, a switch or a delete that is on its way when the page is left is waited for. Reads are not.</summary>
    [Fact]
    public void AWriteIsSaidToRunUntilItWasAnswered() => Run(async () =>
    {
        using var bench = Bench();
        var page = await bench.OpenSourceAsync();
        Assert.False(page.IsWriting);
        var held = bench.Server.Hold("PATCH /sources/s1");
        page.SetName("Renamed");
        var saved = page.SaveAsync();
        Assert.True(page.IsWriting);
        held.SetResult(AdminTvSourcesServer.Json(AdminTvSourcesServer.Source("s1", ("name", "Renamed"))));
        await saved;
        Assert.False(page.IsWriting);

        held = bench.Server.Hold("DELETE /sources/s1");
        page.AskDelete();
        var deleted = page.ConfirmDeleteAsync();
        Assert.True(page.IsWriting);
        page.SetName("Too late");
        Assert.False(page.CanSave);
        await page.SaveAsync();
        Assert.Single(bench.Server.Calls(Patch));
        held.SetResult(new(System.Net.HttpStatusCode.NoContent));
        await deleted;
        Assert.True(page.IsDeleted);
        Assert.False(page.IsWriting);
    });
}
