using System.Text.Json.Nodes;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Admin;
using SiloPlayer.Core.Services.Admin;

namespace SiloPlayer.Tests;

public sealed class AdminTvSourceHealthTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 14, 12, 0, 0, TimeSpan.Zero);
    private static AdminTvSourceRecord Source(params (string, JsonNode?)[] over) => AdminTvSourcesServer.Record(over);
    private static AdminTvGuideSourceRecord Guide(params (string, JsonNode?)[] over) => AdminTvSourcesServer.GuideRecord(over);
    private static T Parse<T>(JsonObject json) => SiloApiClient.AdminTvSourcesParse<T>(json);

    [Fact]
    public void OneFailureDoesNotCountWhileTheServerTriesAgainByItself()
    {
        const string retry = "2026-11-14T13:00:00Z";
        Assert.Equal(AdminTvAttention.None, AdminTvSourceHealth.Attention(Source()));
        Assert.Equal(AdminTvAttention.None, AdminTvSourceHealth.Attention(Source(("status", "failed"), ("consecutive_failures", 1), ("next_retry_at", retry))));
        Assert.Equal(AdminTvAttention.Failing, AdminTvSourceHealth.Attention(Source(("status", "failed"), ("consecutive_failures", 1))));
        Assert.Equal(AdminTvAttention.Failing, AdminTvSourceHealth.Attention(Source(("status", "failed"), ("consecutive_failures", 2), ("next_retry_at", retry))));
        // A server that does not count is taken at its word.
        Assert.Equal(AdminTvAttention.Failing, AdminTvSourceHealth.Attention(Source(("status", "failed"), ("next_retry_at", retry))));
        Assert.Equal(AdminTvAttention.Held, AdminTvSourceHealth.Attention(Source(("status", "held"))));
        Assert.Equal(AdminTvAttention.None, AdminTvSourceHealth.Attention(Source(("status", "held"), ("enabled", false))));
    }

    [Theory]
    [InlineData(4, 10, AdminTvAttention.None)]
    [InlineData(5, 10, AdminTvAttention.Lost)]
    [InlineData(5, 100, AdminTvAttention.Lost)]
    [InlineData(5, 101, AdminTvAttention.None)]
    public void AGuideThatLostAFewListingsIsNotWorthANotice(int lost, int channels, AdminTvAttention expected) =>
        Assert.Equal(expected, AdminTvSourceHealth.Attention(Guide(("channels_lost", lost), ("channel_count", channels))));

    [Fact]
    public void AMissingFileIsNamedWithItsFolderAndAnAddressNever()
    {
        var source = Source(("status", "failed"), ("status_code", "file_not_found"), ("missing_file", "lists/home.m3u"));
        Assert.Equal("Could not find lists/home.m3u in the TV import folder (/srv/tv). Restore the file or select another path in source settings.", AdminTvSourceHealth.FailureReason(source, "/srv/tv"));
        Assert.StartsWith("Could not find lists/home.m3u in the TV import folder. Restore", AdminTvSourceHealth.FailureReason(source, null));
        Assert.Equal("Source refused the request. Check the address and credentials.", AdminTvSourceHealth.FailureReason(Source(("status", "failed"), ("status_code", "denied")), null));
        Assert.Null(AdminTvSourceHealth.FailureReason(Source(("status_code", "denied")), null));
        Assert.Null(AdminTvSourceHealth.FailureReason(Source(("status", "failed"), ("status_code", "shrank")), null));
    }

    [Fact]
    public void AForeignFolderKeepsItsPlaceInAPath()
    {
        const string lists = "\u0642\u0648\u0627\u0626\u0645";
        Assert.Equal("/srv/tv", AdminTvSourcesText.Path("/srv/tv"));
        Assert.Equal("\u202A\u202B" + lists + "\u202C\u200E/\u200Ehome.m3u\u202C", AdminTvSourcesText.Path(lists + "/home.m3u"));
        Assert.Equal("\u202A\u200E/\u200E\u202Acaf\u00E9\u202C\u202C", AdminTvSourcesText.Path("/caf\u00E9"));
    }

    [Fact]
    public void TheStateIsSinceWhenItHasFailedOnceItFailedMoreThanOnce()
    {
        var since = new DateTimeOffset(2026, 11, 13, 9, 0, 0, TimeSpan.Zero);
        Assert.Equal("Last refresh failed", AdminTvSourceHealth.StateText(Source(("status", "failed"), ("failing_since", "2026-11-13T09:00:00Z"), ("consecutive_failures", 1))));
        Assert.Equal("Failing since " + AdminTvSourcesText.DateAndTime(since), AdminTvSourceHealth.StateText(Source(("status", "failed"), ("failing_since", "2026-11-13T09:00:00Z"), ("consecutive_failures", 2))));
        Assert.Equal("Not refreshed yet", AdminTvSourceHealth.StateText(Source(("status", "never_refreshed"))));
        // A guide that lost listings says so under its state.
        var lines = AdminTvSourceHealth.RowState(Guide(("channels_lost", 1)), null);
        Assert.Equal([AdminTvSourceTone.Muted, AdminTvSourceTone.Warning], lines.Select(line => line.Tone));
        Assert.StartsWith("1 channel was missing from the latest guide.", lines[1].Text);
        var failed = AdminTvSourceHealth.RowState(Source(("status", "failed"), ("status_code", "denied")), null);
        Assert.Equal([AdminTvSourceTone.Failure, AdminTvSourceTone.Failure, AdminTvSourceTone.Muted], failed.Select(line => line.Tone));
    }

    [Fact]
    public void AnAddressIsShownToItsHostAndATunersWhole()
    {
        Assert.Equal(("https://example.test", "/\u2022\u2022\u2022"), AdminTvSourceHealth.Address(Source()));
        Assert.Equal(("https://example.test", null), AdminTvSourceHealth.Address(Source(("kind", "tuner"))));
        Assert.Equal(("lists/home.m3u", null), AdminTvSourceHealth.Address(Source(("address_file", "lists/home.m3u"), ("address_origin", null))));
        Assert.Null(AdminTvSourceHealth.Address(Source(("address_origin", null))));
    }

    [Fact]
    public void TheStatusCardTellsAFailingSourceByWhenItLastWorked()
    {
        var well = AdminTvSourceHealth.StatusFacts(Source(("channel_count", 8)), null, Now);
        Assert.Equal(["Status", "Last refresh", "Refresh interval", "Holds", "Address"], well.Select(fact => fact.Label));
        Assert.Equal("6 channels \u00B7 2 unlisted \u00B7 2 concurrent streams", well[3].Lines[0].Text);
        Assert.Equal([false, false, false, false, true], well.Select(fact => fact.Wide));

        var failing = AdminTvSourceHealth.StatusFacts(Source(("status", "failed"), ("status_code", "unreachable"), ("last_success_at", null), ("next_retry_at", "2026-11-14T11:00:00Z")), null, Now);
        Assert.Equal(["Status", "Last succeeded", "Last attempt", "Next retry", "Refresh interval", "Holds", "Address"], failing.Select(fact => fact.Label));
        Assert.True(failing[0].Wide);
        Assert.Equal(["Last refresh failed", "Could not reach the source."], failing[0].Lines.Select(line => line.Text));
        // It has channels, so it worked once: when is not known.
        Assert.Equal("\u2014", failing[1].Lines[0].Text);
        Assert.Equal("Now", failing[3].Lines[0].Text);
        string Next(params (string, JsonNode?)[] over) => AdminTvSourceHealth.StatusFacts(Source([("status", "failed"), .. over]), null, Now)[3].Lines[0].Text;
        Assert.Equal("Manual refresh only", Next(("refresh_interval_seconds", 0)));
        Assert.Equal("Manual refresh only", Next(("enabled", false)));
        Assert.Equal("\u2014", Next());
    }

    [Fact]
    public void AHeldRefreshIsSaidWithWhatItReadAndWhatApplyingItDoes()
    {
        JsonObject Read(int absent, int listed, int added) => new() { ["absent"] = absent, ["listed"] = listed, ["new"] = added, ["since"] = "2026-11-14T10:00:00Z" };
        Assert.Null(AdminTvSourceHealth.Held(Source(("held", Read(5, 1, 0)))));
        var shrank = AdminTvSourceHealth.Held(Source(("status", "held"), ("status_code", "shrank"), ("held", Read(5, 1, 2))))!;
        Assert.Equal("Last refresh would mark 5 of 6 channels as unlisted (1 found). Held to protect the current lineup.", AdminTvSourceHealth.HeldText(shrank));
        var question = AdminTvSourceHealth.HeldQuestion(shrank, 7);
        Assert.Equal("Mark missing channels as unlisted?", question.Title);
        Assert.False(question.Destructive);
        Assert.Contains("2 new channels will be added using your New channels setting.", question.Description);
        Assert.Contains("Channels still unlisted after 7 days", question.Description);
        Assert.Contains("At 0 days, the next refresh", AdminTvSourceHealth.HeldQuestion(shrank, 0).Description);

        var rekeyed = AdminTvSourceHealth.Held(Source(("status", "held"), ("status_code", "rekeyed"), ("held", Read(6, 6, 6))))!;
        Assert.Equal("All channels were replaced (6 unlisted, 6 new). Held to protect the current lineup.", AdminTvSourceHealth.HeldText(rekeyed));
        Assert.True(AdminTvSourceHealth.HeldQuestion(rekeyed, 7).Destructive);

        JsonObject Smaller() => new() { ["channels"] = 3, ["programs"] = 20, ["since"] = "2026-11-14T10:00:00Z" };
        var guide = AdminTvSourceHealth.Held(Guide(("status", "held"), ("status_code", "shrank"), ("held", Smaller())))!;
        Assert.Contains("(3 of 40 channels and 20 of", AdminTvSourceHealth.HeldText(guide));
        Assert.Equal("Publish smaller guide?", AdminTvSourceHealth.HeldQuestion(guide, null).Title);
        var expired = AdminTvSourceHealth.Held(Guide(("status", "held"), ("status_code", "expired"), ("held", Smaller())))!;
        Assert.True(AdminTvSourceHealth.HeldQuestion(expired, null) is { Title: "Publish expired guide?", Destructive: true });
    }

    [Fact]
    public void ATestSaysWhatItFoundOrWhy()
    {
        var found = AdminTvSourceHealth.TestText(Parse<AdminTvSourcesTestResult>(AdminTvSourcesServer.Parse(
            """{"ok":true,"channel_count":631,"capacity":2,"model":"Example","rejected":[{"reason":"duplicate","count":2},{"reason":"other_host","count":9},{"reason":"no_name","count":1}]}""")));
        Assert.True(found.Ok);
        Assert.Equal(["Connected: 631 channels found.", "Device: Example.", "Supports 2 concurrent streams."], found.Sentences);
        // A reason without a text is left out.
        Assert.Equal(["2 duplicate entries", "1 entry missing channel name"], found.Rejected);

        AdminTvSourceTestText Failed(string code, int channels = 0, string? file = null) => AdminTvSourceHealth.TestText(new() { Failure = code, ChannelCount = channels }, file);
        Assert.Equal(["Could not find lists/a.m3u in the TV import folder."], Failed("file_not_found", file: "lists/a.m3u").Sentences);
        Assert.StartsWith("Channel list loaded, but one or more channels", Failed("blocked_address", 3).Sentences[0]);
        Assert.StartsWith("Address is blocked by server network policy.", Failed("blocked_address").Sentences[0]);
        Assert.Equal("Could not reach the source.", Failed("something_new").Sentences[0]);
    }

    [Fact]
    public void AJobIsSaidByWhatItDid()
    {
        var well = Source();
        IReadOnlyList<string> Said(AdminTvRefreshState state, AdminTvAnySource? source = null) => [.. AdminTvSourceHealth.RefreshLines(state, source ?? well).Select(line => line.Text)];
        AdminTvRefreshState Done(params (string, JsonNode?)[] over) => new(AdminTvRefreshPhase.Done, Parse<AdminTvSourcesJob>(AdminTvSourcesServer.Job("succeeded", over)));

        Assert.Empty(Said(AdminTvRefreshState.Idle));
        Assert.Equal(["Waiting to start"], Said(new(AdminTvRefreshPhase.Starting)));
        Assert.Equal(["Loading source"], Said(new(AdminTvRefreshPhase.Running, Parse<AdminTvSourcesJob>(AdminTvSourcesServer.Job("running")))));
        Assert.Equal(["Refresh complete."], Said(Done()));
        Assert.Equal(["Refresh complete: 3 added, 1 updated, 2 unchanged, 0 unlisted.", "Removed 1 unlisted channel.", "4 duplicate entries"],
            Said(Done(("refresh", AdminTvSourcesServer.Parse("""{"added":3,"updated":1,"unchanged":2,"absent":0,"removed":1,"rejected":[{"reason":"duplicate","count":4}]}""")))));
        Assert.Equal(["Refresh complete: 20 programs across 3 channels.", "2 programs were skipped because a channel exceeded 500 programs per day."],
            Said(Done(("kind", "guide_refresh"), ("publish", AdminTvSourcesServer.Parse("""{"channels":3,"programs":20,"capped":2}""")))));
        Assert.StartsWith("Last refresh would mark 5 of 6", Said(Done(("held", AdminTvSourcesServer.Parse("""{"code":"shrank","from":6,"to":1,"absent":5,"since":"2026-11-14T10:00:00Z"}"""))))[0]);
        Assert.Equal(["Refresh is still running after 10 minutes. Stopped waiting; status above was just updated."], Said(new(AdminTvRefreshPhase.StillRunning)));

        // A failure that the status above tells is not told again, unless it was forced.
        AdminTvRefreshState Fails(bool forced) => new(AdminTvRefreshPhase.Done, Parse<AdminTvSourcesJob>(AdminTvSourcesServer.Job("failed", ("failure", "denied"), ("forced", forced))));
        var failing = Source(("status", "failed"), ("status_code", "denied"));
        Assert.Empty(Said(Fails(false), failing));
        Assert.Equal(Said(Fails(false)), Said(Fails(false) with { ReadFailed = true }, failing));
        var timedOut = Done(("state", "failed"), ("failure", "timed_out"));
        Assert.Contains(AdminTvSourceHealth.FailureText("timed_out"), Assert.Single(Said(timedOut, failing)));
        Assert.Equal(Said(timedOut), Said(timedOut with { ReadFailed = true }, failing));
        Assert.Equal("Refresh failed. Source refused the request. Check the address and credentials.", Assert.Single(Said(Fails(false))));
        Assert.Equal(2, Said(Fails(true), failing).Count);
    }

    [Fact]
    public void TheListsRowTellsTheStatusOnceARefreshEndedAfterTheRecordWasRead()
    {
        var record = Source();
        var later = Source(("last_refresh_at", "2026-11-14T11:00:00Z"), ("updated_at", "2026-11-14T10:00:00Z"), ("status", "failed"));
        Assert.Same(later, AdminTvSourceHealth.Latest(record, [later]));
        Assert.Same(record, AdminTvSourceHealth.Latest(record, [Source(("status", "failed"))]));
        Assert.Same(record, AdminTvSourceHealth.Latest(record, null));
        // A row from before an edit made here is not newer, whatever it says.
        var edited = Source(("updated_at", "2026-11-14T10:30:00Z"));
        Assert.Same(edited, AdminTvSourceHealth.Latest(edited, [later]));
    }

    [Fact]
    public void TheSetupStepsLeadToWhatIsLeft()
    {
        AdminTvSourcesSettings on = new() { Enabled = true, LiveEnabled = true }, off = new() { Enabled = true };
        static AdminTvSetupAction[] Actions(IReadOnlyList<AdminTvSetupStep> steps) => [.. steps.Select(step => step.Action)];

        var empty = AdminTvSetupSteps.For(off, [], [])!;
        Assert.Equal([false, false, false, false], empty.Select(step => step.Done));
        Assert.Equal([AdminTvSetupAction.AddSource, AdminTvSetupAction.None, AdminTvSetupAction.None, AdminTvSetupAction.OpenSettings], Actions(empty));
        Assert.Equal(["Connect a source", "Choose channels", "Add a guide", "Enable streaming"], empty.Select(step => step.Title));

        var unchosen = Source(("enabled_count", 0), ("enabled", false));
        var steps = AdminTvSetupSteps.For(on, [unchosen], [])!;
        Assert.Equal([true, false, false, false], steps.Select(step => step.Done));
        Assert.Equal([AdminTvSetupAction.AddSource, AdminTvSetupAction.OpenSource, AdminTvSetupAction.AddGuide, AdminTvSetupAction.OpenSource], Actions(steps));
        Assert.Equal(("Open Harbour list", "s1"), (steps[1].Label, steps[1].SourceId));
        // A missing guide alone does not keep the list up.
        Assert.Null(AdminTvSetupSteps.For(on, [Source()], []));
        Assert.NotNull(AdminTvSetupSteps.For(off, [Source()], [Guide()]));
        // Channels chosen of a source that is off play for no one while another is on.
        Assert.False(AdminTvSetupSteps.For(on, [Source(("enabled_count", 0)), Source(("id", "s2"), ("enabled", false))], [])![1].Done);
    }

    [Fact]
    public void EveryMessageOfTheTableIsWellFormed()
    {
        (string, object?)[] values = [.. new[] { "name", "label", "when", "file", "folder", "reason", "channel", "time", "names", "fields", "parts" }.Select(name => (name, (object?)"x")), .. new[] { "count", "seconds", "start", "line" }.Select(name => (name, (object?)2L)), ("count_text", "2")];
        Assert.All(AdminTvSourcesText.Keys, key =>
        {
            var text = AdminTvSourcesText.T(key, values);
            Assert.NotEqual(key, text);
            Assert.DoesNotContain("plural", text);
            Assert.DoesNotContain('{', text);
        });
    }
}
