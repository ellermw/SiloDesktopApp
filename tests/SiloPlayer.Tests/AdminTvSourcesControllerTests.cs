using System.Net;
using System.Text.Json.Nodes;
using SiloPlayer.Core.Services.Admin;
using static SiloPlayer.Tests.AdminTvSourcesPump;

namespace SiloPlayer.Tests;

/// <summary>The Sources page: lists, switches, notices, active streams, playback, and the dialog that adds a source.</summary>
public sealed class AdminTvSourcesControllerTests
{
    private static string Words(IEnumerable<(string Text, string? Tag)>? parts) => string.Concat((parts ?? []).Select(part => part.Tag == null ? part.Text : "[" + part.Text + "]"));

    [Fact]
    public void TheListsSayHowEachSourceIsDoing() => Run(async () =>
    {
        using var bench = new AdminTvSourcesBench();
        bench.Server.Sources = [AdminTvSourcesServer.Source(), AdminTvSourcesServer.Source("s2", ("kind", "tuner"), ("name", "Roof"), ("enabled", false), ("address_origin", "http://192.0.2.10"))];
        bench.Server.Guides = [AdminTvSourcesServer.Guide()];
        bench.Server.Streams = AdminTvSourcesServer.Watching(1);
        var page = await bench.OpenAsync();
        Assert.True(page.Sources![0] is { Name: "Harbour list", Badge: "Playlist source", Address: "https://example.test", AddressHidden: not null, Enabled: true, Href: "/admin/live/sources/s1" });
        Assert.Equal("6 channels \u00B7 2 enabled \u00B7 4 with guide \u00B7 2 concurrent streams", page.Sources[0].Facts);
        Assert.True(page.Sources[1] is { Badge: "Tuner", AddressHidden: null, Enabled: false });
        Assert.True(page.Guides![0] is { Badge: null, Href: "/admin/live/guide-sources/g1", SwitchLabel: "Enable Harbour guide" });
        await UntilAsync(() => page.CountOf(AdminTvSourcesTab.Watching) == 1, "the count of streams");
        Assert.Equal((2, 1, null), (page.CountOf(AdminTvSourcesTab.Channels), page.CountOf(AdminTvSourcesTab.Guides), page.CountOf(AdminTvSourcesTab.Playback)));
        Assert.Null(page.SetupSteps);
        Assert.Null(page.ListOffNotice);
        Assert.Empty(page.HeldSources);
        Assert.Equal(AdminTvNewSourceKind.Tuner, page.OffersAdd);
        page.SetTab(AdminTvSourcesTab.Guides);
        Assert.Equal(AdminTvNewSourceKind.Guide, page.OffersAdd);
        page.SetTab(AdminTvSourcesTab.Playback);
        Assert.Null(page.OffersAdd);
    });

    [Fact]
    public void TheNoticesSayWhatIsOffAndWhatIsHeld() => Run(async () =>
    {
        using var bench = new AdminTvSourcesBench();
        bench.Server.Settings = AdminTvSourcesServer.Parse("""{"enabled":true,"live_enabled":false}""");
        bench.Server.Sources = [AdminTvSourcesServer.Source("s1", ("status", "held"), ("status_code", "shrank"), ("held", AdminTvSourcesServer.Parse("""{"absent":5,"listed":1,"new":0,"since":"2026-11-14T10:00:00Z"}""")))];
        bench.Server.Guides = [AdminTvSourcesServer.Guide("g1", ("status", "held"), ("status_code", "expired"), ("held", AdminTvSourcesServer.Parse("""{"channels":1,"programs":2,"since":"2026-11-14T10:00:00Z"}""")))];
        var page = await bench.OpenAsync();
        Assert.Equal("Live sources are disabled. [Enable them in settings] so viewers can watch.", Words(page.ListOffNotice));
        Assert.Equal([("Harbour list", "/admin/live/sources/s1"), ("Harbour guide", "/admin/live/guide-sources/g1")], page.HeldSources.Select(held => (held.Name, held.Href)));
        Assert.NotNull(page.SetupSteps);
        // Nobody can be watching: nothing is asked.
        await RestAsync();
        Assert.Empty(bench.Server.Calls("GET /streams"));
        Assert.Equal(0, page.CountOf(AdminTvSourcesTab.Watching));

        bench.Server.Settings = AdminTvSourcesServer.Parse("""{"enabled":false,"live_enabled":true}""");
        await bench.Store.Settings.ReadAgainAsync();
        await UntilAsync(() => Words(page.ListOffNotice).StartsWith("Live is disabled. [Enable it in settings]", StringComparison.Ordinal), "the other notice");
        // Without a source the steps say what to turn on.
        bench.Server.Sources = [];
        await page.RetrySourcesAsync();
        Assert.Null(page.ListOffNotice);
    });

    [Fact]
    public void TurningASourceOnAsksWithItsChannelsAndWarnsOfSharedNumbers() => Run(async () =>
    {
        using var bench = new AdminTvSourcesBench();
        bench.Server.Sources = [AdminTvSourcesServer.Source("s1", ("enabled", false), ("removal_due_count", 1))];
        bench.Server.On("PATCH /sources/s1", _ => AdminTvSourcesServer.Json(bench.Server.Sources[0] = AdminTvSourcesServer.Source("s1", ("etag", "\"s1-2\""))));
        bench.Server.On("GET /channels", AdminTvSourcesServer.Parse("""{"items":[],"counts":{"matching":2,"total":9,"enabled":9,"available":9}}"""));
        var page = await bench.OpenAsync();
        page.AskSwitch("s1", true);
        var question = page.Asking!.Question;
        Assert.Equal("Enable Harbour list?", question.Title);
        Assert.StartsWith("2 enabled channels will appear in the guide for permitted viewers. 1 unlisted channel is past its removal window.", question.Description);
        Assert.False(question.Destructive);
        page.CloseSwitch();
        Assert.Null(page.Asking);
        Assert.Empty(bench.Server.Writes);

        page.AskSwitch("s1", true);
        await page.ConfirmSwitchAsync();
        var write = Assert.Single(bench.Server.Calls("PATCH /sources/s1"));
        Assert.Equal("""{"enabled":true}""", write.Body!.ToJsonString());
        Assert.Equal("\"s1-1\"", write.IfMatch);
        Assert.Null(page.Asking);
        // The lists are in before another switch is taken.
        Assert.True(page.Sources![0].Enabled);
        await UntilAsync(() => bench.Toasts.Count == 1, "the warning");
        Assert.True(bench.Toasts[0] is { Kind: AdminTvSourcesToastKind.Warning, DurationMs: 15_000, ActionLabel: "Show them", ActionHref: "/admin/live/channels?show=shared" });
        Assert.StartsWith("2 channels now share a number", bench.Toasts[0].Message);
    });

    [Fact]
    public void TurningASourceOffAsksWhoIsWatching() => Run(async () =>
    {
        using var bench = new AdminTvSourcesBench();
        bench.Server.Sources = [AdminTvSourcesServer.Source(), AdminTvSourcesServer.Source("s2")];
        var held = bench.Server.Hold("GET /streams");
        var page = await bench.OpenAsync();
        page.AskSwitch("s1", false);
        Assert.StartsWith("Checking active viewers.", page.Asking!.Question.Description);
        Assert.True(page.Asking.Question.Destructive);
        held.SetResult(AdminTvSourcesServer.Json(AdminTvSourcesServer.Watching(2)));
        await UntilAsync(() => page.Asking.Question.Description.EndsWith("2 viewers will be disconnected.", StringComparison.Ordinal), "the number of viewers");
        page.CloseSwitch();

        // Another source's viewers are not this one's.
        bench.Server.Routes.Clear();
        bench.Server.Streams = AdminTvSourcesServer.Watching(2);
        page.AskSwitch("s2", false);
        await UntilAsync(() => page.Asking!.Question.Description.EndsWith("No one is currently watching.", StringComparison.Ordinal), "that nobody watches");
        Assert.False(page.Asking!.Question.Destructive);
        page.CloseSwitch();

        // A viewer whose stream is not listed yet may be anyone's.
        bench.Server.Streams["ingests"] = new JsonArray();
        page.AskSwitch("s2", false);
        await UntilAsync(() => page.Asking!.Question.Description.StartsWith("Could not check active viewers.", StringComparison.Ordinal), "that it is not known");
        Assert.True(page.Asking!.Question.Destructive);
        // It names the source through the channel when the viewer does not say its stream.
        bench.Server.Streams = AdminTvSourcesServer.Watching(1, source: "s2");
        ((JsonObject)bench.Server.Streams["viewers"]![0]!).Remove("ingest_id");
        await bench.Store.Streams.ReadAgainAsync();
        await UntilAsync(() => page.Asking!.Question.Description.EndsWith("1 viewer will be disconnected.", StringComparison.Ordinal), "the viewer by channel");
    });

    [Fact]
    public void ASwitchThatMeetsAChangeSaysSoAndReadsTheListsAgain() => Run(async () =>
    {
        using var bench = new AdminTvSourcesBench();
        bench.Server.Guides = [AdminTvSourcesServer.Guide()];
        bench.Server.On("PATCH /guide-sources/g1", _ => AdminTvSourcesServer.Problem(412, "precondition_failed", "Changed."));
        var page = await bench.OpenAsync(AdminTvSourcesTab.Guides);
        bench.Server.Guides = [AdminTvSourcesServer.Guide("g1", ("name", "Renamed"))];
        var first = page.SwitchGuideAsync("g1", false);
        Assert.True(page.IsSwitching);
        // One at a time.
        await page.SwitchGuideAsync("g1", false);
        await first;
        Assert.Single(bench.Server.Writes);
        Assert.Equal("This source was modified elsewhere. The list has been reloaded.", Assert.Single(bench.Toasts).Message);
        Assert.Equal("Renamed", page.Guides![0].Name);
        Assert.False(page.IsSwitching);
    });

    /// <summary>A page that is left while a write runs waits for its answer: until then the model says that one is on its way.</summary>
    [Fact]
    public void AWriteIsSaidToRunUntilItWasAnswered() => Run(async () =>
    {
        using var bench = new AdminTvSourcesBench();
        bench.Server.Sources = [AdminTvSourcesServer.Source()];
        bench.Server.Guides = [AdminTvSourcesServer.Guide()];
        bench.Server.Streams = AdminTvSourcesServer.Watching(1);
        var page = await bench.OpenAsync(AdminTvSourcesTab.Watching);
        Assert.False(page.IsWriting);

        var held = bench.Server.Hold("PATCH /guide-sources/g1");
        var switched = page.SwitchGuideAsync("g1", false);
        Assert.True(page.IsWriting);
        held.SetResult(AdminTvSourcesServer.Json(AdminTvSourcesServer.Guide("g1", ("enabled", false))));
        await switched;
        Assert.False(page.IsWriting);

        await UntilAsync(() => page.Streams!.Rows.Count == 1, "the stream");
        held = bench.Server.Hold("POST /streams/in-1/stop");
        var stopped = page.Streams!.StopAsync("in-1");
        Assert.True(page.IsWriting);
        held.SetResult(AdminTvSourcesServer.Json(new()));
        await stopped;
        Assert.False(page.IsWriting);
    });

    // --- Active streams ----------------------------------------------------------------

    [Theory]
    [InlineData("failed")]
    [InlineData("gone")]
    [InlineData("joined")]
    public void AStopConfirmationRequiresTheSameActiveStreamAndAudience(string change) => Run(async () =>
    {
        using var bench = new AdminTvSourcesBench();
        bench.Server.Streams = AdminTvSourcesServer.Watching(2);
        var panel = (await bench.OpenAsync(AdminTvSourcesTab.Watching)).Streams!;
        await UntilAsync(() => panel.IsReady, "the stream");
        await panel.StopAsync("in-1");
        Assert.Equal(2, panel.Asking!.Viewers);
        if (change == "failed") bench.Server.On("GET /streams", _ => AdminTvSourcesServer.Problem(503, "unavailable", "Later."));
        else if (change == "gone") bench.Server.Streams["ingests"] = new JsonArray();
        else bench.Server.Streams = AdminTvSourcesServer.Watching(3);
        await panel.RetryAsync();
        await UntilAsync(() => panel.Asking == null, "the stale question to close");
        await panel.ConfirmStopAsync();
        Assert.Empty(bench.Server.Writes);
        if (change == "joined")
        {
            await panel.StopAsync("in-1");
            Assert.Equal(3, panel.Asking!.Viewers);
        }
    });

    [Fact]
    public void IndependentStopsKeepFailuresOnlyForActiveStreams() => Run(async () =>
    {
        using var bench = new AdminTvSourcesBench();
        bench.Server.Streams = AdminTvSourcesServer.Watching(1);
        bench.Server.Streams["ingests"]!.AsArray().Add((JsonNode)AdminTvSourcesServer.Parse("""{"id":"in-2","channel_id":"ch-2","state":"ready"}"""));
        var panel = (await bench.OpenAsync(AdminTvSourcesTab.Watching)).Streams!;
        await UntilAsync(() => panel.IsReady, "both streams");
        bench.Server.On("POST /streams/in-1/stop", _ => AdminTvSourcesServer.Problem(500, "internal", "No."));
        var held = bench.Server.Hold("POST /streams/in-2/stop");
        var second = panel.StopAsync("in-2");
        await panel.StopAsync("in-1");
        Assert.True(panel.StopFailed);
        held.SetResult(new(HttpStatusCode.NoContent));
        await second;
        Assert.True(panel.StopFailed);
        bench.Server.Streams["ingests"]![0]!["state"] = "ended";
        await panel.StopAsync("in-1");
        Assert.False(panel.StopFailed);
        Assert.Equal("in-2", Assert.Single(panel.Rows).Id);
    });

    [Fact]
    public void AFailedVerificationLeavesTheStopUnknownUntilTheNextPoll() => Run(async () =>
    {
        using var bench = new AdminTvSourcesBench();
        bench.Server.Streams = AdminTvSourcesServer.Watching(1);
        var panel = (await bench.OpenAsync(AdminTvSourcesTab.Watching)).Streams!;
        await UntilAsync(() => panel.IsReady, "the stream");
        bench.Server.On("POST /streams/in-1/stop", _ => AdminTvSourcesServer.Problem(500, "internal", "No."));
        bench.Server.On("GET /streams", _ => AdminTvSourcesServer.Problem(503, "unavailable", "Later."));
        await panel.StopAsync("in-1");
        Assert.True(panel.Failed);
        Assert.False(panel.StopFailed);
        bench.Server.Routes.TryRemove("GET /streams", out _);
        await panel.RetryAsync();
        Assert.True(panel.StopFailed);
    });

    [Fact]
    public void AStreamIsOneRowWithWhoWatchesIt() => Run(async () =>
    {
        using var bench = new AdminTvSourcesBench();
        bench.Server.Sources = [AdminTvSourcesServer.Source()];
        var streams = AdminTvSourcesServer.Watching(3);
        var ingests = streams["ingests"]!.AsArray();
        ingests.Add((JsonNode)AdminTvSourcesServer.Parse("""{"id":"in-2","channel_id":"ch-2","source_id":"s9","state":"grace","stops_first":true,"video_codec":"h264","height":720}"""));
        ingests.Add((JsonNode)AdminTvSourcesServer.Parse("""{"id":"in-3","channel_id":"ch-3","source_id":"s1","state":"starting"}"""));
        ingests.Add((JsonNode)AdminTvSourcesServer.Parse("""{"id":"in-4","channel_id":"ch-4","source_id":"s1","state":"ended"}"""));
        streams["resting"] = new JsonArray(AdminTvSourcesServer.Parse("""{"channel_id":"ch-2","source_id":"s1","reason":"too_slow","output":"hevc","failures":1,"since":"2026-11-14T10:00:00Z","until":"2026-11-14T12:30:00Z"}"""));
        streams["scratch_bytes"] = 1536L * 1024 * 1024;
        streams["scratch_budget_bytes"] = 4L * 1024 * 1024 * 1024;
        bench.Server.Streams = streams;
        bench.Server.On("GET /channels/ch-2", AdminTvSourcesServer.Parse("""{"id":"ch-2","name":"Sports Two"}"""));
        bench.Server.On("GET /channels/ch-3", _ => AdminTvSourcesServer.Problem(503, "unavailable", "Later."));
        var page = await bench.OpenAsync(AdminTvSourcesTab.Watching);
        var panel = page.Streams!;
        await UntilAsync(() => panel.IsReady, "the streams with their names");
        Assert.Equal("Streams: 3 \u00B7 Viewers: 3", panel.Summary);
        Assert.Equal(["News One", "Sports Two", "Channel"], panel.Rows.Select(row => row.Channel));
        var first = panel.Rows[0];
        Assert.True(first is { State: "Playing", IsPlaying: true, Transcoding: true, WouldStop: false, Source: "Harbour list", Viewers: 3, Standing: "Reserved, priority 5", StopLabel: "Stop News One" });
        Assert.Equal("1080i MPEG-2, AC-3", first.Format);
        // Two of the three are one person.
        Assert.Equal("Watched by ana, ben", first.Watching);
        Assert.True(panel.Rows[1] is { State: "Closing", WouldStop: true, Source: null, Format: "720p H.264", Watching: "No active viewers; closing shortly.", Standing: null });
        Assert.StartsWith("Sports Two (until ", Assert.Single(panel.Resting));
        Assert.EndsWith("HEVC clients can still direct play.", panel.Resting[0]);
        Assert.Equal("Live buffer uses 1.5 GiB of 4.0 GiB on disk.", panel.Scratch);
        // Named by who watches it: not read one by one.
        Assert.Empty(bench.Server.Calls("GET /channels/ch-1"));
    });

    [Fact]
    public void OnlyTheServersWordMakesAChannelADeletedOne() => Run(async () =>
    {
        using var bench = new AdminTvSourcesBench();
        bench.Server.Streams = AdminTvSourcesServer.Watching(0);
        var page = await bench.OpenAsync(AdminTvSourcesTab.Watching);
        await UntilAsync(() => page.Streams!.IsReady, "the streams");
        Assert.Equal("Deleted channel", Assert.Single(page.Streams!.Rows).Channel);
    });

    [Fact]
    public void AStreamIsStoppedAtOnceForOneViewerAndAskedForMore() => Run(async () =>
    {
        using var bench = new AdminTvSourcesBench();
        bench.Server.Streams = AdminTvSourcesServer.Watching(1);
        bench.Server.On("POST /streams/in-1/stop", _ =>
        {
            bench.Server.Streams["ingests"] = new JsonArray();
            bench.Server.Streams["viewers"] = new JsonArray();
            return new(HttpStatusCode.NoContent);
        });
        var page = await bench.OpenAsync(AdminTvSourcesTab.Watching);
        var panel = page.Streams!;
        await UntilAsync(() => panel.IsReady, "the streams");
        await panel.StopAsync("in-1");
        Assert.Null(panel.Asking);
        Assert.Empty(panel.Rows);
        Assert.True(panel.IsEmpty);

        bench.Server.Streams = AdminTvSourcesServer.Watching(2);
        await panel.RetryAsync();
        await panel.StopAsync("in-1");
        Assert.True(panel.Asking is { Channel: "News One", Viewers: 2, Working: false });
        Assert.Equal("2 viewers are watching News One. They will be notified and can tune in again.", panel.Asking!.Question.Description);
        Assert.Single(bench.Server.Writes);
        var held = bench.Server.Hold("POST /streams/in-1/stop");
        var stop = panel.ConfirmStopAsync();
        // It stays open until the stop was answered.
        panel.CloseStop();
        Assert.True(panel.Asking is { Working: true });
        Assert.False(panel.Rows[0].CanStop);
        held.SetResult(AdminTvSourcesServer.Problem(500, "internal", "No."));
        await stop;
        Assert.Null(panel.Asking);
        Assert.True(panel.StopFailed);
        // A stream that had already ended was stopped by no one, and nothing failed.
        bench.Server.On("POST /streams/in-1/stop", _ =>
        {
            bench.Server.Streams["ingests"] = new JsonArray();
            return AdminTvSourcesServer.Problem(404, "not_found", "Gone.");
        });
        _ = panel.StopAsync("in-1");
        await panel.ConfirmStopAsync();
        Assert.False(panel.StopFailed);
    });

    // --- Playback --------------------------------------------------------------------------

    [Fact]
    public void PendingDelaySurvivesTabChangesAndAFailedReloadKeepsTheAcknowledgedValue() => Run(async () =>
    {
        const string get = "GET /live/performance", put = "PUT /channels/ch-1/delay";
        using var bench = new AdminTvSourcesBench();
        var performance = AdminTvSourcesServer.Parse("""{"channels":[{"channel_id":"ch-1","channel_name":"News One","fixed_delay_seconds":12}]}""");
        bench.Server.On(get, performance);
        var held = bench.Server.Hold(put);
        var page = await bench.OpenAsync(AdminTvSourcesTab.Playback);
        var panel = page.Playback!;
        await UntilAsync(() => panel.Rows != null, "the delay");
        var saving = panel.SetDelayAsync("ch-1", null);
        page.SetTab(AdminTvSourcesTab.Guides);
        Assert.True(page.IsWriting);
        page.SetTab(AdminTvSourcesTab.Playback);
        Assert.Same(panel, page.Playback);
        Assert.True(panel.Rows![0].Saving);
        await panel.SetDelayAsync("ch-1", 30);
        bench.Server.On(get, _ => AdminTvSourcesServer.Problem(503, "unavailable", "Later."));
        held.SetResult(AdminTvSourcesServer.Json(new() { ["fixed_delay_seconds"] = null }));
        await saving;
        Assert.Single(bench.Server.Calls(put));
        Assert.False(page.IsWriting);
        Assert.True(panel.Failed);
        Assert.Null(panel.Rows[0].Delay);
        bench.Server.On(put, new JsonObject { ["fixed_delay_seconds"] = 12 });
        await panel.SetDelayAsync("ch-1", 12);
        Assert.Equal(2, bench.Server.Calls(put).Count);
        Assert.Equal(12, panel.Rows[0].Delay);
        bench.Server.On(get, performance);
        await panel.ReadAsync();
        Assert.False(panel.Failed);
    });

    [Fact]
    public void ReopeningPlaybackCannotRaceAPendingDelayWrite() => Run(async () =>
    {
        const string get = "GET /live/performance", put = "PUT /channels/ch-1/delay";
        using var bench = new AdminTvSourcesBench();
        var performance = AdminTvSourcesServer.Parse("""{"channels":[{"channel_id":"ch-1","channel_name":"News One","fixed_delay_seconds":12}]}""");
        bench.Server.On(get, performance);
        var held = bench.Server.Hold(put);
        var leaving = await bench.OpenAsync(AdminTvSourcesTab.Playback);
        await UntilAsync(() => leaving.Playback!.Rows != null, "the original delay");
        var saving = leaving.Playback!.SetDelayAsync("ch-1", 20);
        await UntilAsync(() => bench.Server.Calls(put).Count == 1, "the pending write");
        leaving.Shown = false;
        var reopened = (await bench.OpenAsync(AdminTvSourcesTab.Playback)).Playback!;
        await UntilAsync(() => reopened.Rows != null, "the reopened page");
        Assert.True(reopened.Rows![0].Saving);
        await reopened.SetDelayAsync("ch-1", 30);
        performance["channels"]![0]!["fixed_delay_seconds"] = 20;
        held.SetResult(AdminTvSourcesServer.Json(new() { ["fixed_delay_seconds"] = 20 }));
        await saving;
        Assert.Single(bench.Server.Calls(put));
        Assert.False(reopened.Rows[0].Saving);
        // Both panels must read again; their responses can arrive in either order.
        await UntilAsync(() => bench.Server.Calls(get).Count == 4 && reopened.Rows[0].Delay == 20, "the reopened panel's reconciliation");
        Assert.Equal(20, reopened.Rows[0].Delay);
        bench.Server.On(put, new JsonObject { ["fixed_delay_seconds"] = 30 });
        performance["channels"]![0]!["fixed_delay_seconds"] = 30;
        await reopened.SetDelayAsync("ch-1", 30);
        Assert.Equal(2, bench.Server.Calls(put).Count);
        Assert.Equal(30, reopened.Rows[0].Delay);
    });

    [Theory]
    [InlineData(30, 30)]
    [InlineData(12, 20)]
    public void ADelayedPutReconcilesOnlyItsOwnDelayAfterAnotherChannelsVerification(long observed, long expected) => Run(async () =>
    {
        const string get = "GET /live/performance", put = "PUT /channels/ch-1/delay";
        using var bench = new AdminTvSourcesBench();
        var performance = AdminTvSourcesServer.Parse("""
            {"channels":[{"channel_id":"ch-1","channel_name":"News One","fixed_delay_seconds":12},
                         {"channel_id":"ch-2","channel_name":"News Two","fixed_delay_seconds":10}]}
            """);
        bench.Server.On(get, performance);
        var held = bench.Server.Hold(put);
        var panel = (await bench.OpenAsync(AdminTvSourcesTab.Playback)).Playback!;
        await UntilAsync(() => panel.Rows != null, "the original delays");
        var saving = panel.SetDelayAsync("ch-1", 20);
        await UntilAsync(() => bench.Server.Calls(put).Count == 1, "the pending acknowledgement");

        performance["channels"]![0]!["fixed_delay_seconds"] = observed;
        performance["channels"]![1]!["fixed_delay_seconds"] = 15;
        bench.Server.On("PUT /channels/ch-2/delay", new JsonObject { ["fixed_delay_seconds"] = 15 });
        await panel.SetDelayAsync("ch-2", 15);
        Assert.Equal(observed, panel.Rows![0].Delay);
        Assert.True(panel.Rows[0].Saving);

        bench.Server.On(get, _ => AdminTvSourcesServer.Problem(503, "unavailable", "Later."));
        held.SetResult(AdminTvSourcesServer.Json(new() { ["fixed_delay_seconds"] = 20 }));
        await saving;
        Assert.True(panel.Failed);
        Assert.False(panel.Rows[0].Saving);
        Assert.Equal(expected, panel.Rows[0].Delay);
        Assert.Equal(15, panel.Rows[1].Delay);
        bench.Server.On(put, new JsonObject { ["fixed_delay_seconds"] = 12 });
        await panel.SetDelayAsync("ch-1", 12);
        Assert.Equal(2, bench.Server.Calls(put).Count);
        Assert.Equal(12, panel.Rows[0].Delay);
    });

    [Fact]
    public void DelayedPutCannotReplaceANewerReadWhenReconciliationFails() => Run(async () =>
    {
        const string get = "GET /live/performance", put = "PUT /channels/ch-1/delay";
        using var bench = new AdminTvSourcesBench();
        var performance = AdminTvSourcesServer.Parse("""{"channels":[{"channel_id":"ch-1","channel_name":"News One","fixed_delay_seconds":12}]}""");
        bench.Server.On(get, performance);
        var held = bench.Server.Hold(put);
        var leaving = await bench.OpenAsync(AdminTvSourcesTab.Playback);
        await UntilAsync(() => leaving.Playback!.Rows != null, "the original delay");
        var saving = leaving.Playback!.SetDelayAsync("ch-1", 20);
        await UntilAsync(() => bench.Server.Calls(put).Count == 1, "the pending acknowledgement");
        leaving.Shown = false;

        performance["channels"]![0]!["fixed_delay_seconds"] = 30;
        var reopened = (await bench.OpenAsync(AdminTvSourcesTab.Playback)).Playback!;
        await UntilAsync(() => reopened.Rows?[0].Delay == 30, "the newer server value");
        Assert.True(reopened.Rows![0].Saving);
        bench.Server.On(get, _ => AdminTvSourcesServer.Problem(503, "unavailable", "Later."));
        held.SetResult(AdminTvSourcesServer.Json(new() { ["fixed_delay_seconds"] = 20 }));
        await saving;
        await UntilAsync(() => reopened.Failed, "the failed reconciliation");
        Assert.False(reopened.Rows[0].Saving);
        Assert.Equal(30, reopened.Rows[0].Delay);

        performance["channels"]![0]!["fixed_delay_seconds"] = 20;
        bench.Server.On(get, performance);
        bench.Server.On(put, new JsonObject { ["fixed_delay_seconds"] = 20 });
        await reopened.SetDelayAsync("ch-1", 20);
        Assert.Equal(2, bench.Server.Calls(put).Count);
        Assert.Equal(20, reopened.Rows[0].Delay);
        Assert.False(reopened.Failed);
    });

    [Fact]
    public void DelayedVerificationCannotReplaceANewerDelayOnAReopenedPage() => Run(async () =>
    {
        const string get = "GET /live/performance", put = "PUT /channels/ch-1/delay";
        using var bench = new AdminTvSourcesBench();
        var performance = AdminTvSourcesServer.Parse("""{"channels":[{"channel_id":"ch-1","channel_name":"News One","fixed_delay_seconds":12}]}""");
        bench.Server.On(get, performance);
        bench.Server.On(put, new JsonObject { ["fixed_delay_seconds"] = 20 });
        var leaving = await bench.OpenAsync(AdminTvSourcesTab.Playback);
        await UntilAsync(() => leaving.Playback!.Rows != null, "the original delay");
        var verification = bench.Server.Hold(get);
        var saving = leaving.Playback!.SetDelayAsync("ch-1", 20);
        leaving.Shown = false;
        await UntilAsync(() => bench.Server.Calls(get).Count == 2, "the verification read");

        performance["channels"]![0]!["fixed_delay_seconds"] = 30;
        bench.Server.On(get, performance);
        var reopened = (await bench.OpenAsync(AdminTvSourcesTab.Playback)).Playback!;
        await UntilAsync(() => reopened.Rows?[0].Delay == 30, "the newer server value");
        verification.SetResult(AdminTvSourcesServer.Json(performance));
        await saving;
        Assert.False(reopened.Rows![0].Saving);
        Assert.Equal(30, reopened.Rows[0].Delay);
        performance["channels"]![0]!["fixed_delay_seconds"] = 20;
        await reopened.SetDelayAsync("ch-1", 20);
        Assert.Equal(2, bench.Server.Calls(put).Count);
    });

    [Fact]
    public void ADelayIsSavedAtOnceAndReadAgain() => Run(async () =>
    {
        using var bench = new AdminTvSourcesBench();
        long? stored = 12;
        bench.Server.On("GET /live/performance", _ =>
        {
            var answer = AdminTvSourcesServer.Parse("""
                {"since":"2026-11-07T12:00:00Z","channels":[
                 {"channel_id":"ch-1","channel_name":"News One","channel_number":"4.1","source_name":"Harbour list","counted_sessions":3,"counted_watched_seconds":5400,"stall_count":2,"stalled_ms":4600,"gap_seconds":3.25,"automatic_delay_seconds":8},
                 {"channel_id":"ch-2","channel_name":"Sports Two","source_name":"Harbour list","counted_sessions":0,"counted_watched_seconds":0,"stall_count":0,"stalled_ms":0,"automatic_delay_seconds":6}]}
                """);
            if (stored is { } seconds) answer["channels"]![0]!["fixed_delay_seconds"] = seconds;
            return AdminTvSourcesServer.Json(answer);
        });
        bench.Server.On("PUT /channels/ch-1/delay", call => { stored = call.Body!["fixed_delay_seconds"]?.GetValue<long>(); return AdminTvSourcesServer.Json(call.Body!.DeepClone().AsObject()); });
        var page = await bench.OpenAsync(AdminTvSourcesTab.Playback);
        var panel = page.Playback!;
        await UntilAsync(() => panel.Rows != null, "the channels");
        var row = panel.Rows![0];
        Assert.True(row is { Channel: "4.1 News One", Source: "Harbour list", Stalls: "2 stalls (5 s total) over 1.5 h watched", Delay: 12, ChannelHref: "/admin/live/channels/ch-1" });
        Assert.StartsWith("3.3 s", row.Gap);
        Assert.Equal([null, 6, 10, 12, 15, 20, 30], row.Delays.Select(delay => delay.Seconds));
        Assert.Equal(["Automatic (about 8 s)", "6 seconds"], row.Delays.Take(2).Select(delay => delay.Text));
        Assert.True(panel.Rows[1] is { Channel: "Sports Two", Stalls: "Not reported", Gap: "None", Delay: null });

        await panel.SetDelayAsync("ch-1", 12);
        Assert.Empty(bench.Server.Writes);
        await panel.SetDelayAsync("ch-1", null);
        Assert.Null(panel.Rows[0].Delay);
        Assert.False(panel.Rows[0].Saving);
        Assert.Equal("Delay saved for News One.", Assert.Single(bench.Toasts).Message);
        bench.Server.On("PUT /channels/ch-1/delay", _ => AdminTvSourcesServer.Problem(422, "validation_failed", "Not that long."));
        await panel.SetDelayAsync("ch-1", 30);
        Assert.True(bench.Toasts[1] is { Kind: AdminTvSourcesToastKind.Error, Message: "Not that long." });
        Assert.Null(panel.Rows[0].Delay);

        // Read each time it is opened.
        page.SetTab(AdminTvSourcesTab.Channels);
        Assert.Null(page.Playback);
        page.SetTab(AdminTvSourcesTab.Playback);
        await UntilAsync(() => bench.Server.Calls("GET /live/performance").Count == 3 && page.Playback!.Rows != null, "a new read");
    });

    // --- Adding -----------------------------------------------------------------------------

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RescanningDropsAnUnavailableTunerAndItsTest(bool addedElsewhere) => Run(async () =>
    {
        using var bench = new AdminTvSourcesBench();
        const string scan = "POST /sources/tuner/discover";
        var tuner = AdminTvSourcesServer.Parse("""{"device_id":"20EF34AB","model":"Roof","tuner_count":2}""");
        bench.Server.On(scan, _ => AdminTvSourcesServer.Items([tuner]));
        bench.Server.On("POST /sources/test", new JsonObject { ["ok"] = true });
        var page = await bench.OpenAsync();
        page.StartAdding(AdminTvNewSourceKind.Tuner);
        var adding = page.Adding!;
        await UntilAsync(() => !adding.IsScanning, "the scan");
        adding.PickDevice("20EF34AB");
        await adding.TestAsync();
        Assert.NotNull(adding.Tested);
        if (addedElsewhere) tuner["source_id"] = "s1";
        else bench.Server.On(scan, _ => AdminTvSourcesServer.Items([]));
        await adding.ScanAsync();
        Assert.Empty(adding.Device);
        Assert.Null(adding.Tested);
        Assert.False(adding.HasUsableDevice);
        await adding.TestAsync();
        await adding.SubmitAsync();
        Assert.Single(bench.Server.Calls("POST /sources/test"));
        Assert.Empty(bench.Server.Calls("POST /sources"));
        adding.PickDevice(AdminTvNewSource.Manual);
        await adding.ScanAsync();
        Assert.Equal(AdminTvNewSource.Manual, adding.Device);
    });

    [Fact]
    public void ThePageOpensItsDialogFromItsAddress() => Run(async () =>
    {
        using var bench = new AdminTvSourcesBench();
        Assert.Equal(AdminTvNewSourceKind.Tuner, AdminTvSourcesController.AddingOf("tuner"));
        Assert.Null(AdminTvSourcesController.AddingOf("x"));
        bench.Server.On("POST /sources/tuner/discover", _ => AdminTvSourcesServer.Items([AdminTvSourcesServer.Parse("""{"device_id":"20EF34AB","model":"Example Tuner 2","tuner_count":2}"""),
            AdminTvSourcesServer.Parse("""{"device_id":"30AA","tuner_count":1,"source_id":"s1"}""")]));
        var page = bench.Page();
        page.Open(AdminTvSourcesTab.Channels, AdminTvNewSourceKind.Tuner);
        var adding = page.Adding!;
        Assert.True(adding.IsScanning);
        await UntilAsync(() => !adding.IsScanning, "the scan");
        Assert.Equal(["Example Tuner 2", "Tuner"], adding.Tuners.Select(AdminTvNewSource.TunerName));
        Assert.Equal("2 tuners \u00B7 20EF34AB", AdminTvNewSource.TunerFacts(adding.Tuners[0]));
        // One that has a source cannot be picked.
        adding.PickDevice("30AA");
        Assert.Equal("", adding.Device);
        await adding.SubmitAsync();
        Assert.Equal("Select a discovered tuner, or enter its address manually.", adding.Error);
        adding.PickDevice("20EF34AB");
        Assert.Equal("Example Tuner 2", adding.Name);
        Assert.Null(adding.Error);

        // It has gone away since: said where it was picked.
        bench.Server.On("POST /sources", _ => AdminTvSourcesServer.Problem(422, "validation_failed", "Refused.", "body.tuner.device_id", "no tuner with this id answered"));
        await adding.SubmitAsync();
        Assert.Equal("""{"kind":"tuner","tuner":{"device_id":"20EF34AB"},"name":"Example Tuner 2","enabled":true}""", Assert.Single(bench.Server.Calls("POST /sources")).Body!.ToJsonString());
        Assert.Equal("no tuner with this id answered", adding.TunerError);
        Assert.Null(adding.Error);

        // Only a scan that was asked for searches again.
        adding.SetKind(AdminTvNewSourceKind.Playlist);
        adding.SetKind(AdminTvNewSourceKind.Tuner);
        Assert.Equal("", adding.Device);
        await RestAsync();
        Assert.Single(bench.Server.Calls("POST /sources/tuner/discover"));
        await adding.ScanAsync();
        Assert.Equal(2, bench.Server.Calls("POST /sources/tuner/discover").Count);
        adding.Leave();
        Assert.Null(page.Adding);
    });

    [Fact]
    public void APlaylistIsTriedAddedAndFollowedByAGuide() => Run(async () =>
    {
        using var bench = new AdminTvSourcesBench();
        bench.Server.On("POST /sources/test", AdminTvSourcesServer.Parse("""{"ok":true,"channel_count":631,"capacity":0,"rejected":[]}"""));
        bench.Server.On("POST /sources", _ => AdminTvSourcesServer.Json(AdminTvSourcesServer.Source("s9", ("name", "Example provider")), 201));
        bench.Server.On("POST /sources/s9/refresh", AdminTvSourcesServer.Job("queued"));
        bench.Server.On("POST /guide-sources", _ => AdminTvSourcesServer.Json(AdminTvSourcesServer.Guide("g9"), 201));
        var page = await bench.OpenAsync();
        (AdminTvNewSourceKind Kind, string Id)? added = null;
        page.Added += (kind, id) => added = (kind, id);
        page.StartAdding(AdminTvNewSourceKind.Playlist);
        var adding = page.Adding!;
        var focused = new List<AdminTvSourceField>();
        adding.FocusAsked += focused.Add;
        await adding.SubmitAsync();
        Assert.Equal("Enter a name.", adding.NameError);
        Assert.Equal("Enter an address.", adding.AddressError);
        Assert.Equal([AdminTvSourceField.Name], focused);
        adding.SetName("Example provider");
        adding.SetAddress(adding.Address with { Value = "https://example.test/list" });
        adding.SetLimit("17");
        await adding.SubmitAsync();
        Assert.Equal("Enter a whole number from 1 to 16.", adding.LimitError);
        adding.SetLimit("2");
        await adding.TestAsync();
        Assert.Equal("Connected: 631 channels found.", Assert.Single(adding.Tested!.Sentences));
        Assert.Equal("""{"kind":"playlist","playlist":{"url":"https://example.test/list"}}""", Assert.Single(bench.Server.Calls("POST /sources/test")).Body!.ToJsonString());
        // An address that changes is not what was tried.
        adding.SetAddress(adding.Address with { AllowPrivate = true });
        Assert.Null(adding.Tested);
        adding.SetAddress(adding.Address with { AllowPrivate = false });

        await adding.SubmitAsync();
        Assert.Equal("""{"kind":"playlist","playlist":{"url":"https://example.test/list"},"name":"Example provider","enabled":true,"stream_limit":2}""",
            Assert.Single(bench.Server.Calls("POST /sources")).Body!.ToJsonString());
        Assert.True(adding is { IsGuideStep: true, Title: "Add a guide", LeaveLabel: "Skip for now", OffersTest: false, Kind: AdminTvNewSourceKind.Guide });
        Assert.StartsWith("Example provider was added and its channels are loading.", adding.Description);
        Assert.Equal(AdminTvSourceField.Dialog, focused[^1]);
        await UntilAsync(() => bench.Server.Calls("POST /sources/s9/refresh").Count == 1, "its channels to load");
        Assert.Null(added);

        adding.SetName("Guide");
        adding.SetAddress(new(AdminTvAddressMode.File, "lists/guide.xml"));
        await adding.SubmitAsync();
        Assert.Equal("""{"file":"lists/guide.xml","name":"Guide","enabled":true}""", Assert.Single(bench.Server.Calls("POST /guide-sources")).Body!.ToJsonString());
        // Either way the source's page opens.
        Assert.Equal((AdminTvNewSourceKind.Playlist, "s9"), added);
        Assert.Null(page.Adding);
        page.StartAdding(AdminTvNewSourceKind.Guide);
        page.Adding!.SetName("Guide");
        page.Adding.SetAddress(new(AdminTvAddressMode.File, "lists/guide.xml"));
        await page.Adding.SubmitAsync();
        Assert.Equal((AdminTvNewSourceKind.Guide, "g9"), added);
    });

    [Fact]
    public void AnAddressAddedBeforeIsSaidOnceTypingRests() => Run(async () =>
    {
        using var bench = new AdminTvSourcesBench();
        bench.Server.Sources = [AdminTvSourcesServer.Source()];
        bench.Server.On("POST /sources/lookup", call => AdminTvSourcesServer.Json(call.Body!["url"]!.GetValue<string>().EndsWith("/list", StringComparison.Ordinal) ? new() { ["id"] = "s1" } : new()));
        var page = await bench.OpenAsync();
        page.StartAdding(AdminTvNewSourceKind.Playlist);
        var adding = page.Adding!;
        foreach (var typed in new[] { "https://", "https://example.test/l", "https://example.test/list" }) adding.SetAddress(adding.Address with { Value = typed });
        Assert.Null(adding.Warning);
        await bench.AdvanceUntilAsync(TimeSpan.FromMilliseconds(401), () => adding.Warning != null, "the warning");
        Assert.Equal("Already added as Harbour list.", adding.Warning);
        // Not once a key press, and the address went in the body alone.
        Assert.Equal("", Assert.Single(bench.Server.Calls("POST /sources/lookup")).Query);
        adding.SetAddress(adding.Address with { Value = "https://example.test/other" });
        Assert.Null(adding.Warning);
        // It is a warning only.
        Assert.Null(adding.AddressError);
        await bench.AdvanceUntilAsync(TimeSpan.FromMilliseconds(401), () => bench.Server.Calls("POST /sources/lookup").Count == 2, "the next lookup");
        await RestAsync();
        Assert.Null(adding.Warning);
    });

    [Fact]
    public void ALimitOfTheServerIsSaidInItsWords() => Run(async () =>
    {
        using var bench = new AdminTvSourcesBench();
        bench.Server.On("POST /guide-sources", _ => AdminTvSourcesServer.Problem(409, "conflict", "This server already has 10 guide sources."));
        var page = await bench.OpenAsync(AdminTvSourcesTab.Guides);
        page.StartAdding(AdminTvNewSourceKind.Guide);
        page.Adding!.SetName("Guide");
        page.Adding.SetAddress(new(AdminTvAddressMode.Url, "https://192.168.1.4/guide"));
        await page.Adding.SubmitAsync();
        Assert.Equal("This server already has 10 guide sources.", page.Adding.Error);
        bench.Server.On("POST /guide-sources", _ => AdminTvSourcesServer.Problem(422, "validation_failed", "Refused.", "body.url", "blocked"));
        await page.Adding.SubmitAsync();
        Assert.StartsWith("Address is blocked by server network policy.", page.Adding.AddressError);
        // Said at its field, and not a second time.
        Assert.Null(page.Adding.Error);
        page.Adding.SetAddress(page.Adding.Address with { AllowPrivate = true });
        Assert.Null(page.Adding.AddressError);
    });
}
