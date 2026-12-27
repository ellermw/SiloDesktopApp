using SiloPlayer.Core.Services.Admin;
using Server = SiloPlayer.Tests.AdminTvChannelServer;

namespace SiloPlayer.Tests;

/// <summary>The page of a live channel: what is set over its source's values, and giving it back (WebUI <c>liveChannelSettings.test.tsx</c>).</summary>
public sealed class AdminTvLiveOverrideTests
{
    private static Server Live(string json = "{}", string live = "{}") => new(Server.Live(json, live));
    private static string[] Patches(AdminTvChannelBench bench) => [.. bench.Server.Of(Server.Patch).Select(call => call.Body!.ToJsonString())];

    [Fact]
    public void ALiveChannelHasItsSourceAndNoSchedule()
    {
        var server = Live(live: """{"present":false,"source":{"id":"src-1","name":"Made-up list","enabled":false,"number_mode":"source"}}""");
        server.GuideMatch = "guide_id";
        AdminTvChannelBench.Run(server, async bench =>
        {
            await bench.OpenAsync();
            var page = bench.Page;
            Assert.Equal((true, "World News", null, "Made-up list", "src-1"), (page.IsLive, page.ShownName, page.ShownNumber, page.SourceName, page.SourceId));
            Assert.StartsWith("Plays the stream from its live source.", page.Subtitle);
            Assert.Equal(["Unlisted by source", "Source disabled"], page.LiveStates);
            Assert.Equal("Matched by guide ID", page.GuideMatch);
            Assert.Equal((null, false, null), (bench.Schedule, page.OffersDelete, page.Schedule));
            Assert.Equal("?limit=1&channel_id=live-1", server.Of(Server.Station).Single().Query);
            // The number is the source's business: nothing is asked of the numbers, nor of the ratings.
            Assert.Empty(server.Of(Server.Numbers));
            Assert.Empty(server.Of(Server.Ratings));
        }, withSchedule: true);
    }

    [Fact]
    public void GivesTheNameAndNumberBackToTheSource()
    {
        AdminTvChannelBench.Run(Live(), async bench =>
        {
            await bench.OpenAsync();
            var page = bench.Page;
            Assert.Equal(new("Source name: News", "Use source name", "News"), page.NameNote);
            Assert.Equal(new("Source number: 7", "Use source number", "7"), page.NumberNote);
            page.SetName(page.NameNote!.Value!);
            page.SetNumber(page.NumberNote!.Value!);
            Assert.Equal((null, null), (page.NameNote, page.NumberNote));
            Assert.Equal(("Unsaved: Live channel", ""), (page.SaveMessage, page.SaveHint));
            await page.SaveAsync();
            Assert.Equal(["""{"name":"News","number":"7"}"""], Patches(bench));
            Assert.False(page.IsDirty);
        });
    }

    [Theory]
    // An untouched value keeps the flag it was saved with; an edited one stands over the source's when it differs from it.
    [InlineData("A", "A", "B", true, true)]
    [InlineData("A", "A", "B", false, false)]
    [InlineData("C", "A", "B", false, true)]
    [InlineData("B", "A", "B", true, false)]
    public void AValueStandsOverTheSourcesAsTheServerDecidesIt(string typed, string saved, string source, bool stored, bool overrides) =>
        Assert.Equal(overrides, AdminTvChannelPageController.Overrides(typed, saved, source, stored));

    [Fact]
    public void ExplicitResetsSendEvenOverridesWhoseTextAlreadyMatchesTheSource()
    {
        var server = Live("""{"name":"News","number":"7"}""");
        AdminTvChannelBench.Run(server, async bench =>
        {
            await bench.OpenAsync();
            var page = bench.Page;
            Assert.False(page.IsDirty);
            page.UseSourceName();
            page.UseSourceNumber();
            Assert.Equal((true, null, null), (page.IsDirty, page.NameNote, page.NumberNote));
            page.Discard();
            Assert.False(page.IsDirty);
            Assert.NotNull(page.NameNote);
            Assert.NotNull(page.NumberNote);
            page.UseSourceName();
            page.UseSourceNumber();
            server.Channel!["live"]!["name_overridden"] = false;
            server.Channel["live"]!["number_overridden"] = false;
            await page.SaveAsync();
            Assert.Equal(["""{"name":"News","number":"7"}"""], Patches(bench));
            Assert.Equal((false, null, null), (page.IsDirty, page.NameNote, page.NumberNote));
        });
    }

    [Fact]
    public void EqualTextResetsSurviveCompetingOverridesAndReportBothConflicts()
    {
        var server = Live("""{"name":"News","number":"7"}""");
        server.Refuse(Server.Patch, 412, "precondition_failed", "Changed.");
        AdminTvChannelBench.Run(server, async bench =>
        {
            await bench.OpenAsync();
            var page = bench.Page;
            page.UseSourceName();
            page.UseSourceNumber();
            server.Channel = Server.Live("""{"name":"Local News","number":"9","etag":"\"latest\""}""");
            await page.SaveAsync();
            Assert.True(page.HasConflict);
            server.Answers.Clear();
            await page.ReloadAsync();
            Assert.Equal(("News", "7", true), (page.Details.Name, page.Details.Number, page.IsDirty));
            Assert.Contains("Name, Channel number", page.Reloaded!.Kept);
            Assert.Contains("Name, Channel number", page.Reloaded.Overwrites);
            await page.SaveAsync();
            Assert.Equal("""{"name":"News","number":"7"}""", Patches(bench).Last());
            Assert.Equal("\"latest\"", server.Of(Server.Patch).Last().IfMatch);
        });
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ResetsFollowRefreshedSourceValuesUnlessAlreadySatisfied(bool initiallyEqual)
    {
        var server = Live(initiallyEqual ? """{"name":"News","number":"7"}""" : "{}");
        server.Refuse(Server.Patch, 412, "precondition_failed", "Changed.");
        AdminTvChannelBench.Run(server, async bench =>
        {
            await bench.OpenAsync();
            var page = bench.Page;
            page.UseSourceName();
            page.UseSourceNumber();
            await page.SaveAsync();
            server.Channel!["live"]!["source_name"] = "News Plus";
            server.Channel["live"]!["source_number"] = "8";
            await page.ReloadAsync();
            Assert.Equal(("News Plus", "8"), (page.Details.Name, page.Details.Number));
            Assert.Contains("Name, Channel number", page.Reloaded!.Kept);
            Assert.Null(page.Reloaded.Overwrites);
            await page.SaveAsync();
            Assert.Equal("""{"name":"News Plus","number":"8"}""", Patches(bench).Last());
            server.Channel = Server.Live("""{"name":"News Plus","number":"8"}""",
                """{"source_name":"News Plus","source_number":"8","name_overridden":false,"number_overridden":false}""");
            await page.ReloadAsync();
            Assert.False(page.IsDirty);
            Assert.Null(page.Reloaded!.Kept);
        });
    }

    [Theory]
    [InlineData("name_overridden")]
    [InlineData("number_overridden")]
    public void AnIncompleteReloadCannotClearAPendingSourceReset(string missing)
    {
        var server = Live();
        server.Refuse(Server.Patch, 412, "precondition_failed", "Changed.");
        AdminTvChannelBench.Run(server, async bench =>
        {
            await bench.OpenAsync();
            var page = bench.Page;
            if (missing == "name_overridden") page.UseSourceName(); else page.UseSourceNumber();
            var draft = page.Details;
            await page.SaveAsync();
            server.Answers.Clear();
            server.Channel = Server.Live("""{"name":"Local News","number":"9","etag":"\"latest\""}""");
            server.Channel["live"]!.AsObject().Remove(missing);
            await page.ReloadAsync();
            Assert.True(page.HasConflict);
            Assert.NotNull(page.WriteError);
            Assert.Equal(draft, page.Details);
            Assert.False(page.CanSave);
            await page.SaveAsync();
            Assert.Single(Patches(bench));
            server.Channel["live"]![missing] = true;
            await page.ReloadAsync();
            Assert.NotNull(page.Reloaded!.Kept);
            await page.SaveAsync();
            var expected = missing == "name_overridden" ? """{"name":"News"}""" : """{"number":"7"}""";
            Assert.Equal([expected, expected], Patches(bench));
            Assert.Equal("\"latest\"", server.Of(Server.Patch).Last().IfMatch);
        });
    }

    [Fact]
    public void ANumberIsGivenBackToListOrderByClearingIt()
    {
        AdminTvChannelBench.Run(Live(live: """{"source":{"id":"src-1","name":"Made-up list","enabled":true,"number_mode":"list_order"}}"""), async bench =>
        {
            await bench.OpenAsync();
            Assert.Equal(("Reset to list order", ""), (bench.Page.NumberNote!.Action, bench.Page.NumberNote.Value));
            bench.Page.SetNumber("");
            Assert.Null(bench.Page.NumberNote);
            await bench.Page.SaveAsync();
            Assert.Equal(["""{"number":null}"""], Patches(bench));
        });
        AdminTvChannelBench.Run(Live(live: """{"source":{"id":"src-1","name":"Made-up list","enabled":true,"number_mode":"ignore"}}"""), async bench =>
        {
            await bench.OpenAsync();
            Assert.Equal(new("Source numbers are disabled; custom numbers are kept."), bench.Page.NumberNote);
        });
    }

    [Fact]
    public void TheSourcesOwnNumberIsTakenWhateverItLooksLike()
    {
        AdminTvChannelBench.Run(Live(live: """{"source_number":"7 HD"}"""), async bench =>
        {
            await bench.OpenAsync();
            bench.Page.SetNumber("7 HD");
            Assert.Null(bench.Page.NumberError);
            bench.Page.SetNumber("8 HD");
            Assert.NotNull(bench.Page.NumberError);
            bench.Page.SetName(" ");
            await bench.Page.SaveAsync();
            Assert.Equal(("Enter a name.", AdminTvChannelFocus.Name), (bench.Page.NameError, bench.Focused.Single()));
        });
    }

    [Fact]
    public void ClearsACallSignAndAColorTheSourceDoesNotGiveAndGoesBackToItsLogo()
    {
        AdminTvChannelBench.Run(Live("""{"callsign":"WN","color":"teal","logo_url":"/uploaded.png"}""", """{"name_overridden":false,"number_overridden":false,"source_logo_url":"/source.png"}"""), async bench =>
        {
            await bench.OpenAsync();
            var page = bench.Page;
            Assert.Null(page.NameNote);
            Assert.Equal(("Using custom uploaded logo.", "Use source logo", true, "/uploaded.png"), (page.LogoStatus, page.RemoveLogoLabel, page.CanRemoveLogo, page.LogoShown.Url));
            Assert.Equal(("Clear call sign", "Clear color"), (page.CallsignNote.Action, page.ColorNote.Action));
            page.SetCallsign("");
            page.SetColor("");
            page.SetLogo(AdminTvLogoDraft.Remove);
            Assert.Equal((null, null), (page.CallsignNote.Action, page.ColorNote.Action));
            Assert.Equal(("Will revert to the source logo on save.", "/source.png"), (page.LogoStatus, page.LogoShown.Url));
            await page.SaveAsync();
            Assert.Equal(["""{"callsign":null,"color":null}"""], Patches(bench));
            Assert.Equal([Server.Patch, Server.NoLogo], bench.Server.Writes);
            Assert.Equal(("Using source logo.", false), (page.LogoStatus, page.CanRemoveLogo));
        });
    }

    [Fact]
    public void KeepsTheNameAndThePendingLogoAcrossAConflictWhileTakingTheLatestNumber()
    {
        var server = Live("""{"logo_url":"/uploaded.png"}""", """{"source_logo_url":"/source.png"}""");
        server.Refuse(Server.Patch, 412, "precondition_failed", "changed");
        AdminTvChannelBench.Run(server, async bench =>
        {
            await bench.OpenAsync();
            var page = bench.Page;
            page.SetName("Local News");
            page.SetLogo(AdminTvLogoDraft.Remove);
            await page.SaveAsync();
            server.Answers.Clear();
            server.Channel = Server.Live("""{"number":"41","logo_url":"/replacement.png","etag":"\"changed\""}""", """{"source_logo_url":"/source.png"}""");
            await page.ReloadAsync();
            Assert.Equal(("Local News", "41"), (page.Details.Name, page.Details.Number));
            Assert.Equal("Another admin also edited logo. Saving will overwrite their changes.", page.Reloaded!.Overwrites);
            await page.SaveAsync();
            Assert.Equal("""{"name":"Local News"}""", Patches(bench).Last());
            Assert.Equal(Server.NoLogo, server.Writes.Last());
            // What a save of this page left is shown without the notice of the reload before it.
            Assert.Null(page.Reloaded);
        });
    }

    [Fact]
    public void ACollectionThatKeepsItsGroupInSyncIsTickedThereAndNotHere()
    {
        var server = Live("""{"collection_ids":["3"]}""", """{"source_group":"News"}""");
        const string synced = """{"groups":[{"source_id":"src-1","group":"News","state":"following"}]}""";
        server.Collections.AddRange([Server.Collection("3", "Kids", synced), Server.Collection("4", "Late", synced), Server.Collection("5", "Own")]);
        AdminTvChannelBench.Run(server, async bench =>
        {
            await bench.OpenAsync();
            // One that left the channel out can take it from here.
            Assert.Equal([("3", true, "Synced from News"), ("4", false, null), ("5", false, (string?)null)], bench.Page.Memberships.Select(row => (row.Id, row.Ticked, row.Synced)));
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ASourceRefreshCanMakeARemovalSyncedEvenOnRetry(bool onRetry)
    {
        var server = Live("""{"collection_ids":["3"]}""", """{"source_group":"News"}""");
        server.Collections.Add(Server.Collection(json: """{"channel_ids":["live-1"],"groups":[{"source_id":"src-1","group":"Sports","state":"following"}]}"""));
        const string put = "PUT collections/3/channels";
        AdminTvChannelBench.Run(server, async bench =>
        {
            await bench.OpenAsync();
            bench.Page.SetMembership("3", false);
            void Refresh() => server.Channel!["live"]!["source_group"] = "Sports";
            if (onRetry)
                server.Answers[put] = () =>
                {
                    Refresh();
                    return AdminTvServer.Problem(412, "precondition_failed", "Changed.");
                };
            else Refresh();
            await bench.Page.SaveAsync();
            Assert.True(bench.Page.HasConflict);
            Assert.Equal(onRetry ? 1 : 0, server.Of(put).Count());
            Assert.Equal("News", bench.Page.Channel!.Live!.SourceGroup);
            await bench.Page.ReloadAsync();
            Assert.Equal("Synced from Sports", Assert.Single(bench.Page.Memberships).Synced);
            Assert.False(bench.Page.IsDirty);
        });
    }

    // --- Turning it off -----------------------------------------------------------------

    [Fact]
    public void AsksBeforeItTurnsOffAChannelSomeoneIsWatching()
    {
        var server = Live();
        server.Viewers = 2;
        AdminTvChannelBench.Run(server, async bench =>
        {
            await bench.OpenAsync();
            var page = bench.Page;
            page.SetEnabled(false);
            await page.SaveAsync();
            Assert.Equal((true, true, "Disable 1 channel?", "Hides this channel from Live. 2 active viewers will be disconnected.", "Disable"),
                (page.AskingOff, page.OffEndsStreams, page.OffTitle, page.OffText, page.OffConfirm));
            // It follows who is watching while it asks.
            server.Viewers = 0;
            bench.Time.Advance(TimeSpan.FromSeconds(30));
            await AdminTvChannelBench.UntilAsync(() => page.Watching == 0, "the viewers to leave");
            Assert.Equal(("Hides this channel from Live. No one is currently watching.", false), (page.OffText, page.OffEndsStreams));
            page.CloseOff();
            Assert.Equal((false, true, false), (page.AskingOff, page.IsDirty, page.IsBusy));
            Assert.Empty(server.Writes);
            server.Viewers = 1;
            await page.SaveAsync();
            await page.ConfirmOffAsync();
            Assert.Equal(["""{"enabled":false}"""], Patches(bench));
            Assert.Equal((false, false), (page.AskingOff, page.IsDirty));
        });
    }

    [Fact]
    public void TurnsItOffAtOnceWhileNobodyIsWatchingOrLiveIsOff()
    {
        AdminTvChannelBench.Run(Live(), async bench =>
        {
            await bench.OpenAsync();
            bench.Page.SetEnabled(false);
            var save = bench.Page.SaveAsync();
            // The form waits for the answer and for the write.
            Assert.Equal((true, false), (bench.Page.IsBusy, bench.Page.CanEdit));
            await save;
            Assert.Equal((false, 1), (bench.Page.AskingOff, Patches(bench).Length));
        });
        var off = Live();
        (off.LiveEnabled, off.Viewers) = (false, 3);
        AdminTvChannelBench.Run(off, async bench =>
        {
            await bench.OpenAsync();
            await AdminTvChannelBench.UntilAsync(() => bench.Page.LiveOn == false, "the settings");
            bench.Page.SetEnabled(false);
            await bench.Page.SaveAsync();
            Assert.Empty(off.Of(Server.Streams));
            Assert.Single(Patches(bench));
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AnOldOffAnswerCannotBypassTheViewerCheck(bool refreshFails)
    {
        var server = Live();
        server.LiveEnabled = false;
        AdminTvChannelBench.Run(server, async bench =>
        {
            await bench.OpenAsync();
            await AdminTvChannelBench.UntilAsync(() => bench.Page.LiveOn == false, "the old off setting");
            server.LiveEnabled = true;
            server.Viewers = 1;
            if (refreshFails)
            {
                bench.Time.Advance(TimeSpan.FromMinutes(2));
                server.Refuse(Server.Settings, 500, "internal_error", "Unavailable.");
            }
            bench.Page.SetEnabled(false);
            await bench.Page.SaveAsync();
            Assert.Equal(2, server.Of(Server.Settings).Count());
            Assert.Single(server.Of(Server.Streams));
            Assert.Equal((true, 1), (bench.Page.AskingOff, bench.Page.Watching));
            Assert.Empty(server.Writes);
        });
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"enabled":true}""")]
    [InlineData("""{"live_enabled":false}""")]
    public void AnIncompleteSettingsRefreshCannotBypassTheViewerCheck(string answer)
    {
        var server = Live();
        server.LiveEnabled = false;
        AdminTvChannelBench.Run(server, async bench =>
        {
            await bench.OpenAsync();
            await AdminTvChannelBench.UntilAsync(() => bench.Page.LiveOn == false, "the old off setting");
            server.Viewers = 1;
            server.Answers[Server.Settings] = () => AdminMonitorKit.Json(answer);
            bench.Page.SetEnabled(false);
            await bench.Page.SaveAsync();
            Assert.Single(server.Of(Server.Streams));
            Assert.Equal((true, 1), (bench.Page.AskingOff, bench.Page.Watching));
            Assert.Empty(server.Writes);
        });
    }

    [Theory]
    [InlineData(501, false)]
    [InlineData(500, true)]
    public void AsksWhenTheServerCannotSayWhoIsWatchingButNotWhenItHasNoLiveChannels(int status, bool asks)
    {
        var server = Live();
        server.Refuse(Server.Streams, status, "internal_error", "It broke.");
        AdminTvChannelBench.Run(server, async bench =>
        {
            await bench.OpenAsync();
            bench.Page.SetEnabled(false);
            await bench.Page.SaveAsync();
            Assert.Equal(asks, bench.Page.AskingOff);
            if (!asks) return;
            await AdminTvChannelBench.UntilAsync(() => bench.Page.WatchingState == AdminTvWatchingState.Unknown, "the failure");
            Assert.EndsWith("Could not check active viewers.", bench.Page.OffText);
        });
    }

    [Fact]
    public void AServerSlowToAnswerIsNotWaitedFor()
    {
        var server = Live();
        server.Held[Server.Streams] = new TaskCompletionSource().Task;
        AdminTvChannelBench.Run(server, async bench =>
        {
            await bench.OpenAsync();
            bench.Page.SetEnabled(false);
            var save = bench.Page.SaveAsync();
            await AdminTvChannelBench.UntilAsync(() => server.Of(Server.Streams).Any(), "the read");
            bench.Time.Advance(TimeSpan.FromSeconds(2));
            await save;
            Assert.Equal((true, AdminTvWatchingState.Checking), (bench.Page.AskingOff, bench.Page.WatchingState));
            Assert.EndsWith("Checking active viewers\u2026", bench.Page.OffText);
        });
    }
}
