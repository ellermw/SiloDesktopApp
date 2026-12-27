using System.Text.Json.Nodes;
using SiloPlayer.Core.Models.Admin;
using SiloPlayer.Core.Services.Admin;

namespace SiloPlayer.Tests;

/// <summary>What the server suggests for a channel and what a search of the guides finds (WebUI <c>guidePicker.test.tsx</c>).</summary>
public sealed class AdminTvGuideOffersTests
{
    private static readonly Task<HttpResponseMessage?> ServerAnswers = Task.FromResult<HttpResponseMessage?>(null);

    private static JsonObject Suggestion(string key, string name, string reason) => new()
    {
        ["guide_source_id"] = "g1", ["channel_key"] = key, ["display_names"] = new JsonArray(name), ["reason"] = reason,
    };

    private static void Run(Func<AdminTvSourceChannelsBench, AdminTvGuideOffers, Task> test) => AdminTvSourceChannelsBench.Run(bench => test(bench, new(bench.Api, bench.Lease, bench.Time)));

    [Fact]
    public void AGuideIdOthersShareIsShownAndNotOffered() => Run(async (bench, offers) =>
    {
        bench.Server.Suggestions = [Suggestion("a", "Alpha", "guide_id"), Suggestion("b", "Beta", "similar"), Suggestion("s", "Shared", "shared_guide_id")];
        bench.Server.SuggestionsPartial = true;
        var changes = 0;
        using var suggested = new AdminTvGuideSuggested(offers, () => changes++);
        var reading = suggested.FollowAsync("ch-1");
        Assert.True(suggested.IsPending);
        await reading;
        Assert.Equal([new("g1", "a", "Alpha", "guide_id"), new("g1", "b", "Beta", "similar")], suggested.Offers);
        Assert.Equal("Shared", suggested.Shared.Single().Label);
        Assert.True(suggested is { Partial: true, IsPending: false, Failed: false });
        Assert.Equal(2, changes);
    });

    [Fact]
    public void SuggestionsAreGoodForHalfAMinuteAndShownWhileTheyAreReadAgain() => Run(async (bench, offers) =>
    {
        bench.Server.Suggestions = [Suggestion("a", "Alpha", "guide_id")];
        int Asked() => bench.Server.Asked.Count(op => op.EndsWith("/guide-suggestions"));
        async Task<AdminTvGuideSuggested> FollowAsync(bool ends = true)
        {
            var suggested = new AdminTvGuideSuggested(offers, () => { });
            var reading = suggested.FollowAsync("ch-1");
            if (ends) await reading;
            return suggested;
        }
        await FollowAsync();
        await FollowAsync();
        Assert.Equal(1, Asked());
        bench.Time.Advance(TimeSpan.FromSeconds(31));
        var again = await FollowAsync(ends: false);
        Assert.True(again is { IsPending: false, Offers.Count: 1 });
        await AdminTvPage.UntilAsync(() => Asked() == 2, "the second read");
        // A write can change what is suggested. A read that fails leaves what is shown.
        await AdminTvPage.RestAsync();
        offers.MarkStale();
        bench.Server.Intercept = (op, _) => op.EndsWith("/guide-suggestions") ? Task.FromResult<HttpResponseMessage?>(AdminTvServer.Problem(503, "unavailable", "Try again.")) : ServerAnswers;
        Assert.True(await FollowAsync() is { Failed: false, Offers.Count: 1 });
        Assert.Equal(3, Asked());
        var other = new AdminTvGuideSuggested(offers, () => { });
        await other.FollowAsync("ch-2");
        Assert.True(other is { Failed: true, IsPending: false, Offers.Count: 0 });
    });

    [Fact]
    public void SeveralGuidesAreOneListByNameThatGrowsAtItsEnd() => Run(async (bench, offers) =>
    {
        bench.Server.GuideRows = 2;
        bench.Server.GuideChannels["g1"] = [("1", "Uno 10"), ("2", "Uno 2"), ("3", "Uno 1")];
        bench.Server.GuideChannels["g2"] = [("1", "Uno 5")];
        using var search = new AdminTvGuideSearch(offers, () => { });
        await search.AskAsync(["g1", "g2"], "uno");
        // Numbers in names are read as numbers.
        Assert.Equal(["Uno 2", "Uno 5", "Uno 10"], search.Offers.Select(offer => offer.Label));
        Assert.Equal("g2", search.Offers[1].GuideSourceId);
        Assert.True(search.HasMore);
        await search.MoreAsync();
        // The next page of the one guide that has one: nothing on screen moves for it.
        Assert.Equal(["Uno 2", "Uno 5", "Uno 10", "Uno 1"], search.Offers.Select(offer => offer.Label));
        Assert.False(search.HasMore);
        Assert.Equal(3, bench.Server.Asked.Count(op => op.EndsWith("/channels") && op.Contains("guide-sources")));
        // The same search within a minute is not sent again.
        using var next = new AdminTvGuideSearch(offers, () => { });
        await next.AskAsync(["g1", "g2"], "uno");
        Assert.Equal(4, next.Offers.Count);
        Assert.Equal(3, bench.Server.Asked.Count(op => op.EndsWith("/channels") && op.Contains("guide-sources")));
        await search.AskAsync(["g1", "g2"], "");
        Assert.Empty(search.Offers);
    });

    [Fact]
    public void PartialGuideReadsKeepFailedFirstAndLaterPositions() => Run(async (bench, offers) =>
    {
        bench.Server.GuideRows = 1;
        bench.Server.GuideChannels["g1"] = [("a", "Uno A"), ("b", "Uno B")];
        bench.Server.GuideChannels["g2"] = [("c", "Uno C")];
        using var search = new AdminTvGuideSearch(offers, () => { });
        var failing = "g2";
        bench.Server.Intercept = (op, _) => op.Contains("/guide-sources/" + failing + "/")
            ? Task.FromResult<HttpResponseMessage?>(AdminTvServer.Problem(503, "unavailable", "")) : ServerAnswers;
        await search.AskAsync(["g1", "g2"], "uno");
        Assert.True(search is { Partial: true, HasMore: true });
        failing = "g1";
        await search.MoreAsync();
        Assert.Equal(["a", "c"], search.Offers.Select(offer => offer.Key));
        Assert.True(search is { Partial: true, HasMore: true });
        failing = "";
        await search.MoreAsync();
        Assert.Equal(["a", "c", "b"], search.Offers.Select(offer => offer.Key));
        Assert.False(search.Partial || search.HasMore);
    });

    [Fact]
    public void AGuideThatCannotBeSearchedDoesNotHideWhatTheOthersFound() => Run(async (bench, offers) =>
    {
        bench.Server.GuideChannels["g1"] = [("1", "Uno")];
        bench.Server.Intercept = (op, _) => op.Contains("/guide-sources/g2/") ? Task.FromResult<HttpResponseMessage?>(AdminTvServer.Problem(503, "unavailable", "")) : ServerAnswers;
        using var search = new AdminTvGuideSearch(offers, () => { });
        await search.AskAsync(["g1", "g2"], "uno");
        Assert.True(search is { Partial: true, Failed: false, Offers.Count: 1 });
        // Another guide is another question: what the first held is gone at once.
        var asking = search.AskAsync(["g2"], "uno");
        Assert.True(search is { IsPending: true, Offers.Count: 0 });
        await asking;
        Assert.True(search is { Failed: true, IsPending: false, HasMore: false });
        // What failed is asked again.
        bench.Server.Intercept = (_, _) => ServerAnswers;
        bench.Server.GuideChannels["g2"] = [("9", "Uno Mas")];
        await search.AskAsync(["g2"], "uno");
        Assert.Equal("Uno Mas", search.Offers.Single().Label);
    });
}

/// <summary>The guide picker of a channel (WebUI <c>guidePicker.test.tsx</c>). The searched guide outlives a picker, so these run one after another.</summary>
public sealed class AdminTvGuidePickerTests
{
    private static AdminTvSourceChannelsServer Server()
    {
        var server = AdminTvSourceChannelsServer.With(2, (row, index) => { if (index == 1) (row.Name, row.Logo) = ("Alpha Sports HD", "/logo"); });
        server.Guides.Add(AdminTvSourceChannelsServer.Guide());
        server.Suggestions =
        [
            new JsonObject { ["guide_source_id"] = "g1", ["channel_key"] = "alpha", ["display_names"] = new JsonArray("Alpha Sports"), ["reason"] = "guide_id" },
            new JsonObject { ["guide_source_id"] = "g1", ["channel_key"] = "alpha2", ["display_names"] = new JsonArray("Alpha Sports 2"), ["reason"] = "similar" },
        ];
        return server;
    }

    private static void Run(Func<AdminTvSourceChannelsBench, Task> test, AdminTvSourceChannelsServer? server = null) => AdminTvSourceChannelsBench.Run(test, server ?? Server());

    private static async Task<AdminTvGuidePickerModel> OpenAsync(AdminTvSourceChannelsBench bench, string id = "ch-1")
    {
        if (bench.Controller.IsOpening) await bench.OpenAsync();
        var picker = bench.Controller.OpenPicker(bench.Shown(id))!;
        await AdminTvPage.UntilAsync(() => !picker.IsWaiting, "the suggestions");
        return picker;
    }

    private static async Task SearchAsync(AdminTvSourceChannelsBench bench, AdminTvGuidePickerModel picker, string text)
    {
        picker.SetTyped(text);
        Assert.True(picker.IsWaiting);
        bench.Time.Advance(TimeSpan.FromMilliseconds(250));
        await AdminTvPage.UntilAsync(() => !picker.IsWaiting, "the search");
    }

    [Fact]
    public void MapsASuggestionInOneClickUnderTheChannelsValidator() => Run(async bench =>
    {
        var picker = await OpenAsync(bench);
        Assert.Equal("Guide for Alpha Sports HD", picker.Title);
        Assert.Equal([("Guide ID match", true), ("Similar name", false)], picker.Offers.Select(offer => picker.BadgeOf(offer)!.Value));
        // Opening it and reading its suggestions maps nothing, and searches nothing.
        Assert.Empty(bench.Server.Writes);
        Assert.DoesNotContain(bench.Server.Asked, op => op.Contains("guide-sources"));
        var reads = bench.Server.Reads.Count;
        var picking = picker.PickAsync(picker.Offers[1]);
        Assert.True(picker.IsPicking);
        await picker.PickAsync(picker.Offers[0]);
        await picking;
        var write = Assert.Single(bench.Server.Writes);
        Assert.Equal(("PUT /api/v2/admin/tv/channels/ch-1/guide", "\"ch-1-1\""), (write.Op, write.IfMatch));
        AdminTvSourceChannelsBench.Same("""{"match":"override","guide_source_id":"g1","channel_key":"alpha2"}""", write.Body);
        Assert.Equal(["Success: Alpha Sports HD mapped to Alpha Sports 2. Listings appear in about 5 minutes."], bench.Said);
        Assert.Null(bench.Controller.Picker);
        // The row shows it at once, with the logo the answer does not carry, and the list is read behind it.
        Assert.True(bench.Shown("ch-1") is { LogoUrl: "/logo", Guide: { Match: "override", ChannelKey: "alpha2" }, Etag: "\"ch-1-2\"" });
        await AdminTvPage.UntilAsync(() => bench.Server.Reads.Count > reads, "the list to be read again");
        Assert.Equal(1, bench.SourceAsked);
        Assert.Equal(AdminTvGuideAdviceKind.Behind, bench.Controller.Advice!.Kind);
        await bench.SettleAsync();
        var again = await OpenAsync(bench);
        Assert.Equal("Current", again.BadgeOf(again.Offers[1])!.Value.Text);
    });

    [Fact]
    public void SearchesTheGuidesOnceTypingRests() => Run(async bench =>
    {
        bench.Server.Suggestions = [];
        bench.Server.GuideChannels["g1"] = [("uno.tv", "Uno")];
        var picker = await OpenAsync(bench, "ch-2");
        Assert.Empty(picker.Offers);
        picker.SetTyped("u");
        bench.Time.Advance(TimeSpan.FromMilliseconds(200));
        await SearchAsync(bench, picker, "uno ");
        Assert.Equal(1, bench.Server.Asked.Count(op => op.Contains("guide-sources")));
        Assert.Null(picker.BadgeOf(picker.Offers.Single()));
        await picker.PickAsync(picker.Offers.Single());
        AdminTvSourceChannelsBench.Same("""{"match":"override","guide_source_id":"g1","channel_key":"uno.tv"}""", bench.Server.Writes.Single().Body);
    });

    [Fact]
    public void AnOldSearchCannotBePickedWhileTypingOrReadingItsReplacement() => Run(async bench =>
    {
        bench.Server.GuideChannels["g1"] = [("one", "Uno"), ("two", "Dos")];
        var picker = await OpenAsync(bench);
        await SearchAsync(bench, picker, "uno");
        var old = picker.Offers.Single();
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bench.Server.Intercept = async (op, _) => { if (op.Contains("guide-sources")) await finish.Task; return null; };
        picker.SetTyped("dos");
        await picker.PickAsync(old);
        Assert.Empty(bench.Server.Writes);
        bench.Time.Advance(TimeSpan.FromMilliseconds(250));
        await AdminTvPage.UntilAsync(() => picker.Search.IsPending, "the replacement search");
        await picker.PickAsync(old);
        finish.SetResult();
        await AdminTvPage.UntilAsync(() => !picker.IsWaiting, "the replacement results");
        await picker.PickAsync(old);
        Assert.Empty(bench.Server.Writes);
        Assert.Equal("two", picker.Offers.Single().Key);
    });

    [Fact]
    public void DisabledGuidesDisappearFromSuggestionsAndCannotBeSubmitted() => Run(async bench =>
    {
        bench.Server.Guides.Add(AdminTvSourceChannelsServer.Guide("g2"));
        var picker = await OpenAsync(bench);
        var old = picker.Offers[0];
        bench.Server.Guides[0]["enabled"] = false;
        bench.Show();
        Assert.Empty(picker.Offers);
        await picker.PickAsync(old);
        Assert.Empty(bench.Server.Writes);
        bench.Server.Guides[1]["enabled"] = false;
        bench.Show();
        Assert.Null(bench.Controller.Picker);
    });

    [Fact]
    public void AConflictThatRemovesTheRowClosesItsPickerAndExplainsWhy() => Run(async bench =>
    {
        await bench.OpenAsync();
        await bench.ReadAsync(bench.Controller.ShowUnmatched);
        var picker = await OpenAsync(bench);
        var row = bench.Server.Row("ch-1");
        row.Match = "override";
        row.Version++;
        await picker.PickAsync(picker.Offers[0]);
        await AdminTvPage.UntilAsync(() => bench.Controller.Picker == null, "the obsolete anchor to close");
        Assert.Equal("ch-2", bench.Controller.Rows.Single().ChannelId);
        Assert.Contains("modified elsewhere", bench.Said.Single());
        await picker.PickNoneAsync();
        Assert.Single(bench.Server.Writes);
    });

    [Theory]
    [InlineData(false, 422)]
    [InlineData(true, 412)]
    public void AFailedWriteAfterDismissalIsReported(bool replace, int status) => Run(async bench =>
    {
        var picker = await OpenAsync(bench);
        var answer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bench.Server.Intercept = async (op, _) =>
        {
            if (!op.EndsWith("/guide")) return null;
            await answer.Task;
            return AdminTvServer.Problem(status, status == 412 ? "precondition_failed" : "validation_failed", "Guide unavailable.");
        };
        var writing = picker.PickAsync(picker.Offers[0]);
        bench.Controller.ClosePicker();
        var newer = replace ? await OpenAsync(bench, "ch-2") : null;
        answer.SetResult();
        await writing;
        Assert.Same(newer, bench.Controller.Picker);
        Assert.Equal(AdminTvToastKind.Error, bench.Toasts.Single().Kind);
        Assert.Equal(picker.Error, bench.Toasts.Single().Message);
    });

    [Fact]
    public void AConflictMapsNothingAndTheNextPickCarriesTheNewValidator() => Run(async bench =>
    {
        var picker = await OpenAsync(bench);
        bench.Server.Row("ch-1").Version = 5;
        await picker.PickAsync(picker.Offers[1]);
        Assert.Equal("This channel was modified elsewhere. Review and select again.", picker.Error);
        Assert.Empty(bench.Toasts);
        Assert.Same(picker, bench.Controller.Picker);
        await AdminTvPage.UntilAsync(() => picker.Target.Etag == "\"ch-1-5\"" && !picker.IsWaiting, "the channel to be read again");
        await picker.PickAsync(picker.Offers[1]);
        Assert.Equal("alpha2", bench.Server.Row("ch-1").Key);
        Assert.Null(bench.Controller.Picker);
    });

    [Fact]
    public void ARefusalIsSaidInThePickerWithoutANoticeOfSuccess() => Run(async bench =>
    {
        var picker = await OpenAsync(bench);
        bench.Server.Intercept = (op, _) => Task.FromResult(op.EndsWith("/guide") ? AdminTvServer.Problem(422, "validation_failed", "That guide is off.") : null);
        await picker.PickAsync(picker.Offers[0]);
        Assert.Equal("That guide is off.", picker.Error);
        Assert.True(picker is { IsPicking: false, Offers.Count: 2 });
        Assert.Empty(bench.Toasts);
        Assert.Equal(0, bench.SourceAsked);
    });

    [Fact]
    public void APickFromAnEarlierOpeningLeavesTheNewerOneOpen() => Run(async bench =>
    {
        var picker = await OpenAsync(bench);
        var answer = new TaskCompletionSource();
        bench.Server.Intercept = async (op, _) => { if (op.EndsWith("/guide")) await answer.Task; return null; };
        var picking = picker.PickAsync(picker.Offers[1]);
        bench.Controller.ClosePicker();
        var newer = await OpenAsync(bench);
        answer.SetResult();
        await picking;
        // The write landed and is said; the picker open now goes on, with the channel as it is.
        Assert.Single(bench.Toasts);
        Assert.Same(newer, bench.Controller.Picker);
        await AdminTvPage.UntilAsync(() => newer.Target.Guide.ChannelKey == "alpha2", "the newer picker to follow");
    });

    [Fact]
    public void LeavesAChannelWithoutAGuideAndHandsItBack() => Run(async bench =>
    {
        var picker = await OpenAsync(bench);
        Assert.True(picker is { OffersOff: true, OffersAuto: false });
        await picker.PickNoneAsync();
        AdminTvSourceChannelsBench.Same("""{"match":"off"}""", bench.Server.Writes.Last().Body);
        Assert.Equal(["Success: Channel saved"], bench.Said);
        await bench.SettleAsync();
        var again = await OpenAsync(bench);
        Assert.True(again is { OffersOff: false, OffersAuto: true });
        await again.PickAutoAsync();
        AdminTvSourceChannelsBench.Same("""{"match":"auto"}""", bench.Server.Writes.Last().Body);
        Assert.Equal("none", bench.Server.Row("ch-1").Match);
    });

    [Fact]
    public void TheGuideSearchedStaysForTheNextChannelWhileItIsOn() => Run(async bench =>
    {
        bench.Server.Guides.Add(AdminTvSourceChannelsServer.Guide("g2", "Second guide"));
        bench.Server.Guides.Add(AdminTvSourceChannelsServer.Guide("g3", "Off", enabled: false));
        foreach (var id in new[] { "g1", "g2", "g3" }) bench.Server.GuideChannels[id] = [(id, "Uno of " + id)];
        try
        {
            var picker = await OpenAsync(bench);
            Assert.True(picker.HasSeveralGuides);
            await SearchAsync(bench, picker, "uno");
            Assert.Equal(["Uno of g1", "Uno of g2"], picker.Offers.Select(offer => offer.Label));
            Assert.Equal("Second guide", picker.GuideName(picker.Offers[1].GuideSourceId));
            picker.SearchIn("g2");
            await AdminTvPage.UntilAsync(() => !picker.IsWaiting && picker.Offers.Count == 1, "one guide");
            var next = await OpenAsync(bench, "ch-2");
            Assert.Equal("g2", next.SearchedGuide);
            // Turned off elsewhere: the search goes on in a guide that is on.
            bench.Server.Guides[1]["enabled"] = false;
            bench.Controller.Show(bench.Server.Source(), [.. bench.Server.Guides]);
            Assert.True(next is { SearchedGuide: null, HasSeveralGuides: false });
            await SearchAsync(bench, next, "uno");
            Assert.Equal("Uno of g1", next.Offers.Single().Label);
        }
        finally { new AdminTvGuidePickerModel(bench.Controller.Offers, AdminTvGuideTarget.Of(new()), []).SearchIn(null); }
    });

    [Fact]
    public void NoPickerIsOfferedWhileNoGuideIsOn() => Run(async bench =>
    {
        bench.Server.Guides[0]["enabled"] = false;
        await bench.OpenAsync();
        Assert.False(bench.Controller.CanMatch);
        Assert.Null(bench.Controller.OpenPicker(bench.Shown("ch-1")));
        Assert.Null(bench.Controller.Advice);
    });

    [Fact]
    public void AMatchedChannelLeavesTheOnesWithoutAGuideBeforeTheListIsRead() => Run(async bench =>
    {
        await bench.OpenAsync();
        await bench.ReadAsync(bench.Controller.ShowUnmatched);
        var hold = new TaskCompletionSource();
        var picker = await OpenAsync(bench);
        bench.Server.Intercept = async (op, _) => { if (op.EndsWith("/sources/s1/channels")) await hold.Task; return null; };
        await picker.PickAsync(picker.Offers[0]);
        Assert.Equal(["ch-2"], bench.Controller.Rows.Select(row => row.ChannelId));
        Assert.Equal(1, bench.Controller.Total);
        Assert.Equal("1 channel", bench.Controller.CountText);
        hold.SetResult();
        await bench.SettleAsync();
        Assert.Equal(["ch-2"], bench.Controller.Rows.Select(row => row.ChannelId));
    });
}
