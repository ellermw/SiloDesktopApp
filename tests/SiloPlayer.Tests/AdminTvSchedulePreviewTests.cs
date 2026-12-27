using System.Text.Json.Nodes;
using SiloPlayer.Core.Services.Admin;
using Server = SiloPlayer.Tests.AdminTvScheduleServer;

namespace SiloPlayer.Tests;

/// <summary>The live preview: when it asks, what it says, and what it keeps on screen (WebUI <c>ChannelPreviewPane</c>).</summary>
public sealed class AdminTvSchedulePreviewTests
{
    private static JsonObject Rule(string name) => new() { ["ordering"] = name };

    private static string Plain(string text) => text.Replace('\u202f', ' ').Replace('\u00a0', ' ');

    /// <summary>A preview by itself, over the made-up server.</summary>
    private static void Run(Func<AdminTvScheduleBench, AdminTvSchedulePreviewer, Task> test, Server? server = null) => AdminTvScheduleBench.Run(async bench =>
    {
        using var preview = new AdminTvSchedulePreviewer((body, ct) => bench.Api.PreviewAsync(bench.Owner, body, ct), AdminTvScheduleBench.Times, bench.Time);
        await test(bench, preview);
    }, server);

    private static void Show(AdminTvSchedulePreviewer preview, string name, bool saved = false, bool first = false) =>
        preview.Show(Rule(name), new() { ["ordering"] = name, ["count_only"] = true }, saved, first);

    private static Task Until(Func<bool> condition, string what) => AdminTvPage.UntilAsync(condition, what);

    [Fact]
    public void TheCountAnswersFirstAndTheScheduleOnceTheRuleRested() => Run(async (bench, preview) =>
    {
        Assert.Equal((AdminTvPreviewState.Empty, false, ""), (preview.State, preview.IsWorking, preview.Status));
        Show(preview, "a");
        Assert.Equal((AdminTvPreviewState.Loading, true, "Building preview\u2026"), (preview.State, preview.IsWorking, preview.Status));
        bench.Time.Advance(TimeSpan.FromMilliseconds(249));
        await AdminTvPage.RestAsync();
        Assert.Empty(bench.Server.Calls);
        bench.Time.Advance(TimeSpan.FromMilliseconds(1));
        await Until(() => preview.Status == "9 titles match", "the count");
        Assert.Equal((AdminTvPreviewState.Loading, false), (preview.State, preview.StatusIsSpokenOnly));
        Assert.Equal(0, bench.Server.CountOf(Server.Preview));
        bench.Time.Advance(TimeSpan.FromMilliseconds(450));
        await Until(() => preview.State == AdminTvPreviewState.Shown, "the schedule");
        Assert.Equal(("8 titles match", true, false, false), (preview.Status, preview.StatusIsSpokenOnly, preview.IsWorking, preview.MustSay));
        Assert.Equal(["8 titles", "19 movies and episodes", "No repeats for 14 days", "23h 24m of programs"], preview.Facts);
        Assert.Equal(3, preview.Lane!.Cells.Count);
        Assert.Same(preview.Lane, preview.Lane);
    });

    [Fact]
    public void WhatWasShownStaysUntilTheNextAnswer() => Run(async (bench, preview) =>
    {
        // The page opens with a rule: nobody is typing, so it is asked for at once.
        Show(preview, "a", first: true);
        await Until(() => preview.State == AdminTvPreviewState.Shown, "the first");
        var lane = preview.Lane;
        Show(preview, "b");
        Assert.Equal((AdminTvPreviewState.Shown, true, "Updating\u2026", false), (preview.State, preview.IsWorking, preview.Status, preview.StatusIsSpokenOnly));
        Assert.Same(lane, preview.Lane);
        // Typing on starts the pause over, and only the last rule is asked for.
        bench.Time.Advance(TimeSpan.FromMilliseconds(600));
        Show(preview, "c");
        bench.Time.Advance(TimeSpan.FromMilliseconds(600));
        await AdminTvPage.RestAsync();
        Assert.Equal(["a"], bench.Server.BodiesOf(Server.Preview).Select(body => body["ordering"]!.GetValue<string>()));
        bench.Time.Advance(TimeSpan.FromMilliseconds(100));
        await Until(() => !preview.IsWorking, "the last");
        Assert.Equal(["a", "c"], bench.Server.BodiesOf(Server.Preview).Select(body => body["ordering"]!.GetValue<string>()));
        Assert.NotSame(lane, preview.Lane);
        // A rule that names nothing leaves nothing to show.
        preview.Show(null, null);
        Assert.Equal((AdminTvPreviewState.Empty, true), (preview.State, preview.MustSay));
        Assert.Null(preview.Lane);
        Show(preview, "d");
        Assert.Equal(AdminTvPreviewState.Loading, preview.State);
    });

    [Fact]
    public void AnAnswerToAnEarlierRuleIsDropped()
    {
        var release = new TaskCompletionSource();
        var server = new Server();
        Run(async (bench, preview) =>
        {
            server.Held[Server.Preview] = release.Task;
            Show(preview, "a", first: true);
            await Until(() => server.CountOf(Server.Preview) == 1, "the first request");
            Show(preview, "b");
            server.Held.Clear();
            release.SetResult();
            await AdminTvPage.RestAsync();
            Assert.Equal(AdminTvPreviewState.Loading, preview.State);
            bench.Time.Advance(AdminTvSchedulePreviewer.PreviewRest);
            await Until(() => preview.State == AdminTvPreviewState.Shown, "the second");
        }, server);
    }

    [Fact]
    public void AnAnswerIsGoodForHalfAMinuteAndUntilASave() => Run(async (bench, preview) =>
    {
        async Task Shown(string name)
        {
            Show(preview, name);
            if (preview.IsWorking) bench.Time.Advance(AdminTvSchedulePreviewer.PreviewRest);
            await Until(() => !preview.IsWorking, name);
        }
        await Shown("a");
        await Shown("b");
        Show(preview, "a");
        Assert.False(preview.IsWorking);
        Assert.Equal(2, bench.Server.CountOf(Server.Preview));
        await Shown("b");
        Assert.Equal(2, bench.Server.CountOf(Server.Preview));
        bench.Time.Advance(TimeSpan.FromSeconds(31));
        await Shown("a");
        Assert.Equal(3, bench.Server.CountOf(Server.Preview));
        // A save changes what the channel goes on from: the same rule is asked for again at once, and what is shown is not faded meanwhile.
        var before = preview.Data;
        Show(preview, "a", saved: true);
        Assert.False(preview.IsWorking);
        await Until(() => bench.Server.CountOf(Server.Preview) == 4 && !ReferenceEquals(before, preview.Data), "the preview after the save");
        // A rule the save changed follows after its pause, as any other.
        Show(preview, "b", saved: true);
        Assert.True(preview.IsWorking);
        await AdminTvPage.RestAsync();
        Assert.Equal(4, bench.Server.CountOf(Server.Preview));
        bench.Time.Advance(AdminTvSchedulePreviewer.PreviewRest);
        await Until(() => !preview.IsWorking, "the changed rule");
        Assert.Equal(5, bench.Server.CountOf(Server.Preview));
    });

    [Fact]
    public void ABusyServerIsAskedThreeTimesMoreAndThenOnlyByHand()
    {
        var server = new Server();
        var waits = new Queue<int?>([5, null, 1]);
        server.Answers[Server.Count] = _ => AdminTvServer.Problem(500, "internal", "No count.");
        server.Answers[Server.Preview] = _ => Server.Busy(waits.TryDequeue(out var after) ? after : null);
        Run(async (bench, preview) =>
        {
            Show(preview, "a", first: true);
            await Until(() => preview.State == AdminTvPreviewState.Busy, "busy");
            Assert.Equal(("Server is busy. Retrying in 5 seconds.", true, true), (preview.Problem, preview.MustSay, preview.IsWorking));
            foreach (var (seconds, asked) in new[] { (5, 2), (2, 3), (2, 4) })
            {
                bench.Time.Advance(TimeSpan.FromSeconds(seconds - 0.1));
                await AdminTvPage.RestAsync();
                Assert.Equal(asked - 1, server.CountOf(Server.Preview));
                bench.Time.Advance(TimeSpan.FromSeconds(0.1));
                await Until(() => server.CountOf(Server.Preview) == asked, "request " + asked);
                await AdminTvPage.RestAsync();
            }
            Assert.Equal((AdminTvPreviewState.StillBusy, "Server is still busy; preview unavailable.", false), (preview.State, preview.Problem, preview.IsWorking));
            Assert.Empty(preview.Status);
            bench.Time.Advance(TimeSpan.FromMinutes(1));
            await AdminTvPage.RestAsync();
            Assert.Equal(4, server.CountOf(Server.Preview));
            server.Answers.Clear();
            preview.TryAgain();
            Assert.Equal((AdminTvPreviewState.Loading, true), (preview.State, preview.IsWorking));
            await Until(() => preview.State == AdminTvPreviewState.Shown, "the answer");
        }, server);
    }

    [Fact]
    public void ARefusalIsSaidInTheServersWordsAndIsNotAskedAgain()
    {
        var server = new Server();
        server.Answers[Server.Count] = server.Answers[Server.Preview] = _ => AdminTvServer.Problem(422, "validation", "That library does not exist.");
        Run(async (bench, preview) =>
        {
            Show(preview, "a", first: true);
            await Until(() => preview.State == AdminTvPreviewState.Failed, "the refusal");
            Assert.Contains("That library does not exist.", preview.Problem);
            Assert.False(preview.IsWorking);
            Assert.Empty(preview.Status);
            // A connection that broke has no text worth showing.
            server.Answers[Server.Preview] = _ => throw new HttpRequestException("socket 10054");
            preview.TryAgain();
            await Until(() => preview.State == AdminTvPreviewState.Failed, "the failure");
            Assert.Equal("Could not preview this rule.", preview.Problem);
            Assert.Empty(preview.Status);
            // The next edit takes it away.
            server.Answers.Clear();
            Show(preview, "b");
            Assert.Equal((AdminTvPreviewState.Loading, null), (preview.State, preview.Problem));
        }, server);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("reversed")]
    [InlineData("wide")]
    [InlineData("empty")]
    [InlineData("null slot")]
    [InlineData("backwards slot")]
    [InlineData("overlap")]
    [InlineData("too many")]
    public void MalformedSchedulesFailBeforeDrawingAndCanBeRetried(string defect)
    {
        var bad = Server.PreviewAnswer();
        var slots = bad["slots"]!.AsArray();
        switch (defect)
        {
            case "missing": bad.Remove("from"); break;
            case "reversed": bad["to"] = "2026-01-01T19:00:00Z"; break;
            case "wide": bad["from"] = "0002-01-01T00:00:00Z"; break;
            case "empty": bad["slots"] = null; break;
            case "null slot": slots[0] = null; break;
            case "backwards slot": slots[0]!["end_at"] = "2026-01-02T18:00:00Z"; break;
            case "overlap": slots[1]!["start_at"] = "2026-01-02T20:00:00Z"; break;
            case "too many":
                slots.Clear();
                var start = bad["from"]!.GetValue<DateTimeOffset>();
                for (var i = 0; i < 1501; i++) slots.Add(new JsonObject { ["start_at"] = start.AddSeconds(i), ["end_at"] = start.AddSeconds(i + 1) });
                break;
        }
        var server = new Server();
        server.Answers[Server.Preview] = _ => AdminTvServer.Json(bad);
        Run(async (_, preview) =>
        {
            Show(preview, "a", first: true);
            await Until(() => !preview.IsWorking, "the invalid answer");
            Assert.Equal(AdminTvPreviewState.Failed, preview.State);
            Assert.Null(preview.Lane);
            Assert.Null(preview.Data);
            server.Answers.Clear();
            preview.TryAgain();
            await Until(() => preview.State == AdminTvPreviewState.Shown, "the corrected schedule");
            Assert.NotNull(preview.Lane);
        }, server);
    }

    [Theory]
    [InlineData("""{"candidate_count":0,"title_count":0,"slots":[]}""", "Loosen the rules, seasons or episode words, or pick something else.")]
    [InlineData("""{"candidate_count":0,"title_count":3,"slots":[]}""", "Matching titles have no playable files in the selected libraries.")]
    public void NothingMatchesHasTwoReasons(string answer, string hint)
    {
        var server = new Server();
        server.Answers[Server.Preview] = _ => AdminTvServer.Json(Server.PreviewAnswer(answer));
        Run(async (_, preview) =>
        {
            Show(preview, "a", first: true);
            await Until(() => preview.State == AdminTvPreviewState.Nothing, "the answer");
            Assert.Equal((hint, true, true), (preview.NothingHint, preview.MustSay, preview.StatusIsSpokenOnly));
            Assert.Empty(preview.Facts);
            Assert.Null(preview.Lane);
        }, server);
    }

    [Fact]
    public void TooManyFilesAndAShortScheduleAreSaidOverTheRow()
    {
        var server = new Server();
        server.Answers[Server.Preview] = _ => AdminTvServer.Json(Server.PreviewAnswer(
            """{"truncated":true,"total_title_count":61234,"capped":true,"first_repeat_seconds":5400,"first_repeat_title":"Night Harbor","runtime_seconds":156072960,"title_count":19}"""));
        Run(async (_, preview) =>
        {
            Show(preview, "a", first: true);
            await Until(() => preview.State == AdminTvPreviewState.Shown, "the answer");
            Assert.Equal(["More than 50,000 files match", "61,234 total titles match.", "Only the titles in your library longest are scheduled; add a rule or pick fewer libraries to fit them all."], preview.OverLimit);
            Assert.StartsWith("Short runtimes caused", preview.CappedNote);
            Assert.True(preview.MustSay);
            // As many titles as files is said once.
            Assert.Equal(["19 titles", "First repeat after 1h 30m: Night Harbor", "1806.4 days of programs"], preview.Facts);
        }, server);
    }

    [Theory]
    [InlineData("""[{"media_item_id":"1","title":"Cold Meridian","share":0.402},{"share":0.25},{"title":"C","share":0.1},{"title":"D","share":0.05},{"title":"E","share":0.01}]""", "Most airtime: Cold Meridian 40%, Movies 25%, C 10%, D 5%")]
    [InlineData("""[{"share":1}]""", "")]
    [InlineData("[]", "")]
    public void TheMostAirtimeNamesFourAndSaysNothingOfMoviesAlone(string airtime, string expected)
    {
        var server = new Server();
        server.Answers[Server.Preview] = _ => AdminTvServer.Json(Server.PreviewAnswer($$"""{"airtime":{{airtime}}}"""));
        Run(async (_, preview) =>
        {
            Show(preview, "a", first: true);
            await Until(() => preview.State == AdminTvPreviewState.Shown, "the answer");
            Assert.Equal(expected, Plain(preview.Airtime));
        }, server);
    }

    [Theory]
    [InlineData(10, "1m")]
    [InlineData(5400, "1h 30m")]
    [InlineData(172_799, "48h 0m")]
    [InlineData(172_800, "2 days")]
    [InlineData(216_000, "2.5 days")]
    public void ALengthIsInMinutesUnderTwoDays(double seconds, string expected) => Assert.Equal(expected, AdminTvSchedulePreviewer.Span(seconds));

    [Fact]
    public void NothingIsAskedForOnceThePageIsGone() => Run(async (bench, preview) =>
    {
        Show(preview, "a");
        preview.Dispose();
        bench.Time.Advance(TimeSpan.FromSeconds(2));
        await AdminTvPage.RestAsync();
        Assert.Empty(bench.Server.Calls);
        Show(preview, "b");
        bench.Time.Advance(TimeSpan.FromSeconds(2));
        await AdminTvPage.RestAsync();
        Assert.Empty(bench.Server.Calls);
    });
}
