using SiloPlayer.Core.Services.Admin;

namespace SiloPlayer.Tests;

/// <summary>The dialog of one channel (WebUI <c>liveChannelGuide.test.tsx</c>, <c>liveReview.test.tsx</c>).</summary>
public sealed class AdminTvSourceChannelEditTests
{
    private const string Guide = "/channels/ch-1/guide";

    private static void Run(Func<AdminTvSourceChannelsBench, AdminTvSourceChannelEditor, Task> test, Action<AdminTvSourceChannelsRow>? row = null, bool guide = true)
    {
        var server = AdminTvSourceChannelsServer.With(2);
        row?.Invoke(server.Row("ch-1"));
        if (guide) server.Guides.Add(AdminTvSourceChannelsServer.Guide());
        AdminTvSourceChannelsBench.Run(async bench =>
        {
            await bench.OpenAsync();
            bench.Controller.Edit(bench.Shown("ch-1"));
            await test(bench, bench.Controller.Editing!);
        }, server);
    }

    [Fact]
    public void NothingIsSavedUntilSomethingChangedAndOnlyThatIsSent() => Run(async (bench, editor) =>
    {
        Assert.Equal(("Edit Channel 1", "Source name: Source Channel 1. Custom names and numbers persist across refreshes."), (editor.Title, editor.Description));
        Assert.False(editor.CanSave);
        await editor.SaveAsync();
        editor.SetName("Channel 1 ");
        Assert.False(editor.IsDirty);
        editor.SetName("Mine");
        editor.SetNumber("");
        var saving = editor.SaveAsync();
        Assert.True(editor is { IsSaving: true, CanSave: false });
        bench.Controller.CloseEdit();
        Assert.NotNull(bench.Controller.Editing);
        await editor.SaveAsync();
        await saving;
        // A cleared number stays empty.
        AdminTvSourceChannelsBench.Same("""{"items":[{"id":"ch-1","etag":"\"ch-1-1\"","name":"Mine","number":null}]}""", bench.Server.Writes.Single().Body);
        Assert.Null(bench.Controller.Editing);
        Assert.Equal(["Success: Channel saved"], bench.Said);
        Assert.Equal(1, bench.SourceAsked);
        await AdminTvPage.UntilAsync(() => bench.Shown("ch-1") is { Name: "Mine", Number: null }, "the list to show it");
    });

    [Fact]
    public void RenamesFirstThenSetsTheGuideUnderTheValidatorTheRenameAnswered() => Run(async (bench, editor) =>
    {
        editor.SetName("Mine");
        editor.SetWay(AdminTvGuideWay.Off);
        await editor.SaveAsync();
        Assert.Equal(["PATCH /api/v2/admin/tv/channels/bulk", "PUT /api/v2/admin/tv" + Guide], bench.Server.Writes.Select(write => write.Op));
        Assert.Equal("\"ch-1-2\"", bench.Server.Writes.Last().IfMatch);
        AdminTvSourceChannelsBench.Same("""{"match":"off","placeholder_seconds":3600}""", bench.Server.Writes.Last().Body);
        Assert.Null(bench.Controller.Editing);
    });

    [Fact]
    public void ARenameThatLandedIsNotSentAgainWhenTheGuideWasRefused() => Run(async (bench, editor) =>
    {
        var refuse = true;
        bench.Server.Intercept = (op, _) => Task.FromResult(refuse && op.EndsWith(Guide) ? AdminTvServer.Problem(503, "unavailable", "Try again.") : null);
        editor.SetName("Mine");
        editor.SetPlaceholder(7200);
        await editor.SaveAsync();
        Assert.Equal("Try again.", editor.Error);
        Assert.True(editor is { HasWritten: true, IsSaving: false, CanSave: true });
        refuse = false;
        await editor.SaveAsync();
        Assert.Single(bench.Server.WritesOf("/bulk"));
        Assert.Equal(["\"ch-1-2\"", "\"ch-1-2\""], bench.Server.WritesOf(Guide).Select(write => write.IfMatch));
        Assert.Equal(("Mine", 7200L), (bench.Server.Row("ch-1").Name, bench.Server.Row("ch-1").Placeholder));
    });

    [Fact]
    public void KeepsWhatWasTypedWhenTheChannelChangedAndSaysWhatDid() => Run(async (bench, editor) =>
    {
        var stored = bench.Server.Row("ch-1");
        (stored.Enabled, stored.Number, stored.Version) = (true, "77", 4);
        editor.SetName("Typed name");
        await editor.SaveAsync();
        Assert.Same(editor, bench.Controller.Editing);
        Assert.Equal(["Number", "Enabled"], editor.ChangedElsewhere);
        Assert.Equal("Updated elsewhere: Number, Enabled.", editor.ChangedFieldsText);
        // What was left alone takes the newer value.
        Assert.Equal(("Typed name", "77"), (editor.Name, editor.Number));
        await editor.SaveAsync();
        AdminTvSourceChannelsBench.Same("""{"items":[{"id":"ch-1","etag":"\"ch-1-4\"","name":"Typed name"}]}""", bench.Server.Writes.Last().Body);
        Assert.Null(bench.Controller.Editing);
    });

    [Fact]
    public void ANewSlotLengthKeepsTheMappingSomeoneElseMade() => Run(async (bench, editor) =>
    {
        var stored = bench.Server.Row("ch-1");
        (stored.Match, stored.GuideSource, stored.Key, stored.Enabled, stored.Version) = ("override", "g1", "one", true, 9);
        editor.SetPlaceholder(7200);
        await editor.SaveAsync();
        Assert.Equal(["Guide", "Enabled"], editor.ChangedElsewhere);
        // It is asked for by its id alone: the change can have moved it out of the filter.
        Assert.Equal("limit=1&channel_id=ch-1", bench.LastRead);
        await editor.SaveAsync();
        AdminTvSourceChannelsBench.Same("""{"match":"override","guide_source_id":"g1","channel_key":"one","placeholder_seconds":7200}""", bench.Server.Writes.Last().Body);
        Assert.Equal("\"ch-1-9\"", bench.Server.Writes.Last().IfMatch);
    });

    [Fact]
    public void ADeletedChannelCanNoLongerBeSaved() => Run(async (bench, editor) =>
    {
        bench.Server.Row("ch-1").Version = 2;
        bench.Server.Intercept = (op, _) =>
        {
            if (op.StartsWith("PATCH")) bench.Server.List.RemoveAll(row => row.Id == "ch-1");
            return Task.FromResult(op.StartsWith("PATCH") ? AdminTvServer.Problem(412, "precondition_failed", "") : null);
        };
        editor.SetName("Mine");
        await editor.SaveAsync();
        Assert.True(editor is { IsGone: true, CanSave: false, ChangedElsewhere: null, Name: "Mine" });
        bench.Controller.CloseEdit();
        Assert.Null(bench.Controller.Editing);
        await AdminTvPage.UntilAsync(() => bench.Controller.Rows.Count == 1, "the deleted row to disappear");
        Assert.Equal("ch-2", bench.Controller.Rows.Single().ChannelId);
        Assert.Equal(1, bench.Controller.Source.ChannelCount);
    });

    [Fact]
    public void CancellingAConflictRefreshesTheRowAndItsSourceNumber() => Run(async (bench, editor) =>
    {
        var row = bench.Server.Row("ch-1");
        (row.Name, row.SourceNumber, row.Version) = ("Changed", "202", 2);
        editor.SetName("Mine");
        await editor.SaveAsync();
        Assert.Equal("202", editor.OfferedNumber);
        Assert.Contains("Source Changed", editor.Description);
        editor.UseSourceNumber();
        Assert.Equal("202", editor.Number);
        bench.Controller.CloseEdit();
        await AdminTvPage.UntilAsync(() => bench.Shown("ch-1").Etag == row.Etag, "the new validator");
        Assert.Equal("Changed", bench.Shown("ch-1").Name);
    }, row => row.SourceNumber = "101");

    [Fact]
    public void ANameAndANumberAreLookedAtBeforeAnythingIsSent() => Run(async (bench, editor) =>
    {
        var asked = new List<AdminTvSourceChannelField>();
        editor.FocusAsked += asked.Add;
        editor.SetName(" ");
        await editor.SaveAsync();
        Assert.Equal(("Enter a name.", (string?)null), (editor.NameError, editor.Error));
        editor.SetName("Mine");
        Assert.Null(editor.NameError);
        editor.SetNumber("5.x");
        Assert.Equal("Enter a valid channel number, such as 5 or 5.1.", editor.NumberError);
        await editor.SaveAsync();
        editor.SetNumber("5-2");
        editor.SetWay(AdminTvGuideWay.Pick);
        await editor.SaveAsync();
        Assert.Equal("Select a guide channel.", editor.Error);
        Assert.Empty(bench.Server.Writes);
        Assert.Equal([AdminTvSourceChannelField.Name, AdminTvSourceChannelField.Number], asked);
        editor.SetWay(AdminTvGuideWay.Auto);
        Assert.Null(editor.Error);
        // What the server refuses is said at its field, and goes when the field is changed.
        bench.Server.Intercept = (op, _) => Task.FromResult(op.StartsWith("PATCH") ? AdminTvServer.Json(new()
        {
            ["type"] = "https://silo.test/docs/api/v2/problems/validation_failed", ["title"] = "Refused", ["status"] = 422, ["detail"] = "Refused.",
            ["errors"] = new System.Text.Json.Nodes.JsonArray(new System.Text.Json.Nodes.JsonObject { ["code"] = "too_long", ["location"] = "body.items[0].number", ["detail"] = "Too long." }),
        }, 422) : null);
        await editor.SaveAsync();
        Assert.Equal(("Too long.", (string?)null), (editor.NumberError, editor.Error));
        editor.SetNumber("5");
        Assert.Equal(((string?)null, (string?)null), (editor.NumberError, editor.Error));
    });

    [Fact]
    public void TheSourcesOwnNumberIsOfferedBack() => Run((_, editor) =>
    {
        Assert.Equal(("101", "101"), (editor.SourceNumber, editor.OfferedNumber));
        Assert.Null(editor.NumberError);
        editor.UseSourceNumber();
        // It is still said once it is the one typed.
        Assert.Equal(("101", "101", (string?)null), (editor.Number, editor.SourceNumber, editor.OfferedNumber));
        // A number the source gives may stay, whatever it looks like.
        Assert.Null(editor.ListOrderHint);
        return Task.CompletedTask;
    }, row => (row.Number, row.SourceNumber) = ("X9", "101"));

    [Fact]
    public void AProgramTypeIsSetForAllAndGoesBackToAutomatic() => Run(async (bench, editor) =>
    {
        Assert.Equal("kids", editor.Kind);
        editor.SetKind("");
        await editor.SaveAsync();
        AdminTvSourceChannelsBench.Same("""{"items":[{"id":"ch-1","etag":"\"ch-1-1\"","program_kind":null}]}""", bench.Server.Writes.Single().Body);
    }, row => row.Kind = "kids");

    [Fact]
    public void PicksAGuideChannelByHandFromASuggestionOrASearch() => Run(async (bench, editor) =>
    {
        // A channel with no guide is offered suggestions at once.
        Assert.True(editor.OffersSuggestions);
        await AdminTvPage.UntilAsync(() => editor.Suggested.Offers.Count == 1, "the suggestions");
        editor.Pick(editor.Suggested.Offers[0]);
        Assert.True(editor.IsPicked(editor.Suggested.Offers[0]));
        Assert.Equal(AdminTvGuideWay.Pick, editor.Guide.Way);
        editor.SetTyped("uno");
        Assert.False(editor.HasSearch);
        bench.Time.Advance(TimeSpan.FromMilliseconds(250));
        await AdminTvPage.UntilAsync(() => editor.Search.Offers.Count == 1, "the search");
        Assert.True(editor.HasSearch);
        editor.Pick(editor.Search.Offers[0]);
        Assert.False(editor.IsPicked(editor.Suggested.Offers[0]));
        // A key belongs to its guide.
        editor.SetGuideSource("g2");
        Assert.Equal(("g2", ""), (editor.Guide.GuideSourceId, editor.Guide.Key));
        editor.SetGuideSource("g1");
        await AdminTvPage.UntilAsync(() => editor.Search.Offers.Count == 1, "the search of the first guide again");
        editor.Pick(editor.Search.Offers[0]);
        await editor.SaveAsync();
        AdminTvSourceChannelsBench.Same("""{"match":"override","guide_source_id":"g1","channel_key":"uno.tv","placeholder_seconds":3600}""", bench.Server.Writes.Single().Body);
    }, extra: server =>
    {
        server.Guides.Add(AdminTvSourceChannelsServer.Guide("g2", "Second guide"));
        server.GuideChannels["g1"] = [("uno.tv", "Uno")];
        server.Suggestions = [new System.Text.Json.Nodes.JsonObject { ["guide_source_id"] = "g1", ["channel_key"] = "one", ["display_names"] = new System.Text.Json.Nodes.JsonArray("One"), ["reason"] = "similar" }];
    });

    private static void Run(Func<AdminTvSourceChannelsBench, AdminTvSourceChannelEditor, Task> test, Action<AdminTvSourceChannelsServer> extra)
    {
        var server = AdminTvSourceChannelsServer.With(2);
        server.Guides.Add(AdminTvSourceChannelsServer.Guide());
        extra(server);
        AdminTvSourceChannelsBench.Run(async bench =>
        {
            await bench.OpenAsync();
            bench.Controller.Edit(bench.Shown("ch-1"));
            await test(bench, bench.Controller.Editing!);
        }, server);
    }

    [Fact]
    public void AStoredPickOfAGuideThatIsOffStaysListedAndCannotBeChosenAgain() => Run(async (bench, editor) =>
    {
        Assert.Equal(["g1", "g2"], editor.ListedGuides.Select(guide => guide.Id));
        Assert.Equal(["g1"], editor.UsableGuides.Select(guide => guide.Id));
        Assert.Equal(new(AdminTvGuideWay.Pick, "g2", "two", 3600), editor.Guide);
        Assert.False(editor.IsDirty);
        editor.SetTyped("two");
        bench.Time.Advance(TimeSpan.FromMilliseconds(250));
        await AdminTvPage.RestAsync();
        Assert.False(editor.CanSearch);
        Assert.DoesNotContain(bench.Server.Asked, op => op.Contains("/guide-sources/g2/"));
        editor.Pick(new("g2", "other", "Other", "similar"));
        Assert.False(editor.IsDirty);
        editor.SetName("Mine");
        await editor.SaveAsync();
        Assert.Single(bench.Server.Writes);
        Assert.Empty(bench.Server.WritesOf(Guide));
    }, extra: server =>
    {
        server.Guides.Add(AdminTvSourceChannelsServer.Guide("g2", "Off", enabled: false));
        server.Guides.Add(AdminTvSourceChannelsServer.Guide("g3", "Off too", enabled: false));
        var row = server.Row("ch-1");
        (row.Match, row.GuideSource, row.Key) = ("override", "g2", "two");
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ANewSlotLengthKeepsAStoredPickOnADisabledGuide(bool rename) => Run(async (bench, editor) =>
    {
        if (rename) editor.SetName("Mine");
        editor.SetPlaceholder(7200);
        await editor.SaveAsync();
        Assert.Null(bench.Controller.Editing);
        Assert.Equal(rename ? "Mine" : "Channel 1", bench.Server.Row("ch-1").Name);
        var write = Assert.Single(bench.Server.WritesOf(Guide));
        Assert.Equal(rename ? "\"ch-1-2\"" : "\"ch-1-1\"", write.IfMatch);
        AdminTvSourceChannelsBench.Same("""{"match":"override","guide_source_id":"g2","channel_key":"two","placeholder_seconds":7200}""", write.Body);
    }, extra: server =>
    {
        server.Guides.Add(AdminTvSourceChannelsServer.Guide("g2", "Off", enabled: false));
        var row = server.Row("ch-1");
        (row.Match, row.GuideSource, row.Key) = ("override", "g2", "two");
    });

    [Fact]
    public void DisablingAGuideInvalidatesAnUnsavedPick() => Run(async (bench, editor) =>
    {
        editor.Pick(new("g1", "one", "One", "similar"));
        Assert.True(editor.IsDirty);
        bench.Server.Guides[0]["enabled"] = false;
        bench.Show();
        await editor.SaveAsync();
        Assert.Empty(bench.Server.Writes);
        Assert.Empty(editor.Search.Offers);
        Assert.False(editor.CanSearch);
    });

    [Fact]
    public void WithoutAGuideSourceNothingCanBePicked() => Run((bench, editor) =>
    {
        Assert.False(editor.CanPick);
        editor.SetWay(AdminTvGuideWay.Pick);
        Assert.Equal(AdminTvGuideWay.Auto, editor.Guide.Way);
        Assert.False(editor.OffersSuggestions);
        Assert.DoesNotContain(bench.Server.Asked, op => op.EndsWith("/guide-suggestions"));
        return Task.CompletedTask;
    }, guide: false);
}
