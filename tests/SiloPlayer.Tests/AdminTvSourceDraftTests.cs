using System.Text.Json.Nodes;
using SiloPlayer.Core.Services.Admin;

namespace SiloPlayer.Tests;

public sealed class AdminTvSourceDraftTests
{
    private static readonly AdminTvAddressDraft NewAddress = new(AdminTvAddressMode.Url, "https://example.test/new");

    private static void Same(string expected, JsonObject patch) => Assert.True(JsonNode.DeepEquals(JsonNode.Parse(expected), patch), patch.ToJsonString());

    [Fact]
    public void APatchHoldsOnlyWhatChangedAndNoAddressUnlessOneWasTyped()
    {
        var stored = AdminTvSourcesServer.Record();
        var draft = AdminTvSourceDraft.Of(stored);
        Same("{}", draft.Patch(stored, AdminTvAddressDraft.Keep));
        Assert.False(draft.Edits(stored));
        Same("""{"name":"Roof","stream_limit":4,"refresh_interval_seconds":0,"playlist":{"url":"https://example.test/new"}}""",
            (draft with { Name = " Roof ", StreamLimit = "4", RefreshSeconds = 0 }).Patch(stored, NewAddress));
        Same("""{"new_channels":"on","remove_unlisted_after_days":0,"changes_heavily":true,"infer_program_kinds":false}""",
            (draft with { NewChannels = "on", RemoveDays = " 0 ", ChangesHeavily = true, InferKinds = false }).Patch(stored, AdminTvAddressDraft.Keep));
    }

    [Fact]
    public void ATunersLimitIsNeverSentForTheDeviceSetsIt()
    {
        var stored = AdminTvSourcesServer.Record(("kind", "tuner"));
        var draft = AdminTvSourceDraft.Of(stored) with { StreamLimit = "9" };
        Same("""{"tuner":{"base_url":"http://192.0.2.10"}}""", draft.Patch(stored, new(AdminTvAddressMode.Url, "http://192.0.2.10")));
        Assert.False(draft.Edits(stored));
    }

    [Fact]
    public void ListOrderIsSentWithItsFirstNumberAndAnotherModeWithout()
    {
        var stored = AdminTvSourcesServer.Record();
        var draft = AdminTvSourceDraft.Of(stored);
        Same("""{"number_mode":"list_order","number_start":100}""", (draft with { NumberMode = "list_order", NumberStart = "100" }).Patch(stored, AdminTvAddressDraft.Keep));
        Same("""{"number_mode":"ignore"}""", (draft with { NumberMode = "ignore", NumberStart = "9" }).Patch(stored, AdminTvAddressDraft.Keep));
        var listed = AdminTvSourcesServer.Record(("number_mode", "list_order"), ("number_start", 100));
        Same("""{"number_start":500}""", (AdminTvSourceDraft.Of(listed) with { NumberStart = " 500 " }).Patch(listed, AdminTvAddressDraft.Keep));
    }

    [Fact]
    public void GroupsHiddenByAnotherChoiceAreNotSent()
    {
        var stored = AdminTvSourcesServer.Record();
        var draft = AdminTvSourceDraft.Of(stored).WithNewChannels("groups", stored) with { FollowedGroups = ["Sports", "", "Sports", "News"] };
        Same("""{"new_channels":"groups","followed_groups":["","News","Sports"]}""", draft.Patch(stored, AdminTvAddressDraft.Keep));
        Assert.Equal(["Sports", "", "Sports", "News"], draft.NewlyFollowed(stored));
        // Leaving the groups discards picks that were not saved.
        var left = draft.WithNewChannels("off", stored);
        Same("{}", left.Patch(stored, AdminTvAddressDraft.Keep));
        Assert.Empty(left.FollowedGroups);
        Assert.Empty(left.NewlyFollowed(stored));
        var following = AdminTvSourcesServer.Record(("new_channels", "groups"), ("followed_groups", new JsonArray("News")));
        Assert.Equal(["Sports"], (AdminTvSourceDraft.Of(following) with { FollowedGroups = ["News", "Sports"] }).NewlyFollowed(following));
    }

    [Fact]
    public void ANumberThatCannotBeSentIsStillAnEdit()
    {
        var stored = AdminTvSourcesServer.Record();
        var draft = AdminTvSourceDraft.Of(stored);
        foreach (var wrong in new[] { draft with { StreamLimit = "17" }, draft with { RemoveDays = "366" }, draft with { NumberMode = "list_order", NumberStart = "x" } })
            Assert.True(wrong.Edits(stored));
        Same("{}", (draft with { StreamLimit = "17", RemoveDays = "366" }).Patch(stored, AdminTvAddressDraft.Keep));
        // A first number is of no use in another mode.
        Assert.False((draft with { NumberStart = "x" }).Edits(stored));
    }

    [Theory]
    [InlineData("1", 1L, 1L, 1L)]
    [InlineData(" 16 ", 16L, 16L, 16L)]
    [InlineData("0", null, null, 0L)]
    [InlineData("17", null, 17L, 17L)]
    [InlineData("365", null, 365L, 365L)]
    [InlineData("366", null, 366L, null)]
    [InlineData("1000000", null, 1_000_000L, null)]
    [InlineData("1000001", null, null, null)]
    [InlineData("1.5", null, null, null)]
    [InlineData("-1", null, null, null)]
    [InlineData("two", null, null, null)]
    [InlineData("", null, null, null)]
    public void NumbersAreWholeAndWithinTheirBounds(string text, long? limit, long? start, long? days)
    {
        Assert.Equal(limit, AdminTvSourceDraft.ParseStreamLimit(text));
        Assert.Equal(start, AdminTvSourceDraft.ParseNumberStart(text));
        Assert.Equal(days, AdminTvSourceDraft.ParseRemoveDays(text));
    }

    [Fact]
    public void AStoredIntervalThatTheListLacksStaysOnOffer()
    {
        Assert.Equal([0, 900, 3600, 7200, 21600, 43200, 86400, 604800], AdminTvSourceDraft.RefreshChoicesWith(7200));
        Assert.Equal(AdminTvSourceDraft.RefreshChoices, AdminTvSourceDraft.RefreshChoicesWith(900));
        Assert.Equal("Every 120 minutes", AdminTvSourceHealth.RefreshEveryText(7200));
        Assert.Equal("No schedule", AdminTvSourceHealth.RefreshEveryText(0));
        Assert.Equal("Every week", AdminTvSourceHealth.RefreshEveryText(604800));
    }

    [Fact]
    public void ANewerRecordTakesTheFieldsLeftAloneAndLeavesTheEdits()
    {
        var before = AdminTvSourceDraft.Of(AdminTvSourcesServer.Record());
        var latest = AdminTvSourceDraft.Of(AdminTvSourcesServer.Record(("name", "Theirs"), ("stream_limit", 3), ("refresh_interval_seconds", 900)));
        var draft = before with { Name = "Mine", RefreshSeconds = 900, InferKinds = false };
        var (next, outcome) = AdminTvReloadOutcome.Rebase(AdminTvSourceDraft.Fields, draft, before, latest);
        Assert.Equal("Mine", next.Name);
        Assert.Equal("3", next.StreamLimit);
        Assert.Equal(900, next.RefreshSeconds);
        Assert.False(next.InferKinds);
        Assert.Equal(["Concurrent streams"], outcome.Updated);
        // One that both changed alike is no edit any more.
        Assert.Equal(["Name", "Detect program types automatically"], outcome.Kept);
        Assert.Equal(["Name"], outcome.Overwrites);
        Assert.Equal("Reloaded latest values for: Concurrent streams.", outcome.UpdatedText);
        Assert.Equal("Another admin also edited Name. Saving will overwrite their changes.", outcome.OverwritesText);
        Assert.Equal("Reloaded. No other fields changed.", AdminTvReloadOutcome.Rebase(AdminTvSourceDraft.Fields, before, before, before).Outcome.UpdatedText);
    }

    [Fact]
    public void AGuidesAddressIsNotUnderAMemberOfItsOwn()
    {
        var stored = AdminTvSourcesServer.GuideRecord();
        var draft = AdminTvGuideSourceDraft.Of(stored);
        Same("{}", draft.Patch(stored, AdminTvAddressDraft.Keep));
        Same("""{"name":"Other","refresh_interval_seconds":0,"file":"lists/guide.xml"}""",
            (draft with { Name = "Other ", RefreshSeconds = 0 }).Patch(stored, new(AdminTvAddressMode.File, "lists/guide.xml")));
    }
}
