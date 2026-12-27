using System.Globalization;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Services.Tv;
using SiloPlayer.ViewModels;

namespace SiloPlayer.Tests.LiveGuide;

/// <summary>
/// The Full Guide's rules (WebUI <c>LiveTV.guide.test.tsx</c>, <c>LiveTV.timeline.test.tsx</c>, <c>LiveTV.blocks.test.tsx</c>), driven as the grid
/// drives them. Times are hours from 18:00, which is now.
/// </summary>
public sealed class FullGuideViewModelTests
{
    private const long Minute = 60_000, Hour = 60 * Minute;
    private static readonly long T0 = TvTestClock.Start.ToUnixTimeMilliseconds();

    /// <summary>A lineup whose channels show a program an hour, and channel <see cref="Blocks"/> a run of short ones.</summary>
    private sealed class Guide : IDisposable
    {
        public readonly TvHarness H = new() { Revision = "rev" };
        public readonly List<string> Asked = [];
        public int Total = 200;
        public int ProgramOffsetMinutes;
        public string Blocks = "ch-3";
        public Func<int, bool> Finds = row => row is 4 or 7;
        public string? Matched;
        public Func<string, bool> Fails = _ => false;
        public string Kept = "";
        public readonly FullGuideViewModel View;
        public FullGuideRequest Request = new() { ChannelId = "ch-70", Ready = true };
        public int Changes;

        public Guide()
        {
            H.Respond = request => Task.FromResult(Answer(request));
            H.Snapshot("rev");
            View = new(H.Reads, H.Post);
            View.Changed += () => Changes++;
        }

        private HttpResponseMessage Answer(TvRequest request)
        {
            string? Value(string name) => request.Query.GetValueOrDefault(name);
            if (request.Path.EndsWith("/channels"))
            {
                Asked.Add("place " + Value("around"));
                if (Fails(Asked[^1])) return TvHarness.Problem(503, "unavailable");
                var at = int.Parse(Value("around")![3..], CultureInfo.InvariantCulture);
                if (at >= Total) return TvHarness.Problem(404, "not_found");
                var lineup = Enumerable.Range(0, Total).Where(row => Value("program_kind") == null && Value("q") == null || Finds(row)).ToList();
                var offset = lineup.IndexOf(at);
                if (offset < 0) return TvHarness.Problem(404, "not_found");
                return TvHarness.Json($$"""{"items":[{{TvJson.Channel("ch-" + at)}}],"page":{"has_more":false},"position":{"offset":{{offset}},"total":{{lineup.Count}}},"lineup_revision":"rev"}""");
            }
            if (request.Path.Contains("/programs/"))
            {
                var id = request.Path[(request.Path.LastIndexOf('/') + 1)..];
                Asked.Add("program " + Uri.UnescapeDataString(id));
                return TvHarness.Json($$"""{"id":{{TvJson.Text(Uri.UnescapeDataString(id))}},"channel_id":"ch","title":"T","start_at":"{{TvJson.At(TvTestClock.Start)}}","end_at":"{{TvJson.At(TvTestClock.Start.AddHours(1))}}","categories":[],"is_live":false,"is_new":false,"description":"What it is about."}""");
            }
            if (request.Path.EndsWith("/on-now"))
            {
                Asked.Add("now on " + Value("channel_id"));
                var now = H.Time.GetUtcNow();
                return TvHarness.Json(TvJson.OnNow("rev", now, [TvJson.Item(Value("channel_id")!, "\"now\":" + TvJson.Slot("clip", now, now.AddMinutes(1), channel: Value("channel_id")!))]));
            }
            if (!request.Path.EndsWith("/guide")) return TvHarness.Json("""{"state":"available","allowed":true}""");
            var (start, end) = (DateTimeOffset.Parse(Value("start")!, CultureInfo.InvariantCulture), DateTimeOffset.Parse(Value("end")!, CultureInfo.InvariantCulture));
            var narrowed = Value("q") != null || Value("program_kind") != null;
            var hours = (start - TvTestClock.Start).TotalHours.ToString(CultureInfo.InvariantCulture);
            var asked = $"{hours} {request.Offset}{(Value("q") is { } q ? " q=" + q : "")}{(Value("program_kind") is { } kind ? " kind=" + kind : "")}{(Value("collection_id") is { } c ? " in=" + c : "")}";
            Asked.Add(asked);
            if (Fails(asked)) return TvHarness.Problem(422, "validation_failed");
            var rows = narrowed ? Enumerable.Range(0, Total).Where(Finds).ToList() : [.. Enumerable.Range(0, Total)];
            var items = rows.Skip(request.Offset).Take(50).Select(row => $$"""{"channel":{{TvJson.Channel("ch-" + row, extra: narrowed ? Matched ?? "" : "")}},"cells":[{{string.Join(',', Cells("ch-" + row, start, end))}}]}""");
            return TvHarness.Json($$"""
                {"items":[{{string.Join(',', items)}}],"page":{"has_more":false},"position":{"offset":{{request.Offset}},"total":{{rows.Count}}},"lineup_revision":"rev",
                 "start":"{{Value("start")}}","end":"{{Value("end")}}","server_time":"{{TvJson.At(H.Time.GetUtcNow())}}","timezone":"UTC","utc_offsets":[]{{(Value("q") == null ? "" : ",\"search_revision\":\"s\"")}}}
                """);
        }

        private IEnumerable<string> Cells(string channel, DateTimeOffset start, DateTimeOffset end)
        {
            var first = new DateTimeOffset(start.UtcTicks / TimeSpan.TicksPerHour * TimeSpan.TicksPerHour, TimeSpan.Zero).AddMinutes(ProgramOffsetMinutes);
            for (var at = first > start ? first.AddHours(-1) : first; at < end; at = at.AddHours(1))
            {
                var (from, to) = (at < start ? start : at, at.AddHours(1) > end ? end : at.AddHours(1));
                if (from >= to) continue;
                var id = channel + Kept + "@" + (at - TvTestClock.Start).TotalHours.ToString(CultureInfo.InvariantCulture);
                var what = channel == Blocks ? "\"status\":\"block\",\"block\":{\"start_at\":\"" + TvJson.At(at) + "\",\"end_at\":\"" + TvJson.At(at.AddHours(1)) + "\",\"program_count\":20}"
                    : "\"status\":\"program\"," + TvJson.Slot(id, at, at.AddHours(1), channel: channel)[1..^1];
                yield return $$"""{"start_at":"{{TvJson.At(from)}}","end_at":"{{TvJson.At(to)}}",{{what}}}""";
            }
        }

        public Guide Show(FullGuideRequest? request = null)
        {
            View.Show(Request = request ?? Request);
            H.Pump();
            return this;
        }

        /// <summary>The page is open and the grid has its size: two hours of lanes, and where it was sent.</summary>
        public Guide Open(FullGuideRequest? request = null)
        {
            View.Activate();
            Show(request);
            View.SetSpan(2 * Hour);
            H.Pump();
            Arrive();
            return this;
        }

        /// <summary>The grid is where it was sent, as it tells.</summary>
        public void Arrive() => See((View.Go.ToMs ?? H.Time.GetUtcNow().ToUnixTimeMilliseconds() - View.NowLeadMs) - T0);

        public void See(long from)
        {
            View.See(new(T0 + from, T0 + from + 2 * Hour));
            H.Pump();
        }

        public void Rest() => H.Advance(2);
        public string? Title => View.Selected?.Cell.Program?.Title;

        public void Dispose()
        {
            View.Dispose();
            H.Dispose();
        }
    }

    // ---- opening ---------------------------------------------------------------------------------------------------

    [Fact]
    public void NothingIsReadUntilTheWidthAndTheChannelWatchedLastAreKnownAndThenTheGuideOpensThere()
    {
        using var g = new Guide();
        g.View.Activate();
        g.Show(new() { Ready = false });
        g.View.SetSpan(2 * Hour);
        g.H.Pump();
        Assert.Empty(g.Asked);
        Assert.Null(g.View.State.Sheet);

        g.Show(new() { ChannelId = "ch-70", Ready = true });
        // Its place, one small read, and then only the blocks around it.
        Assert.Equal(["place ch-70", "-1 50"], g.Asked);
        Assert.Equal(((int?)70, "Title ch-70@0"), (g.View.OpeningRow, g.Title));
        Assert.Equal("Title ch-70@0", g.View.Details.Panel!.Heading);
        Assert.Equal(GuideMode.Now, g.View.Mode);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("ch-900")]
    public void WithoutAChannelOrWithOneThatIsGoneItOpensAtTheFirst(string? channel)
    {
        using var g = new Guide().Open(new() { ChannelId = channel, Ready = true });
        Assert.Null(g.View.OpeningRow);
        Assert.Contains("-1 0", g.Asked);
        Assert.Equal("Title ch-0@0", g.Title);
    }

    [Fact]
    public void AnotherListOpensAtItsStartWithItsOwnReads()
    {
        using var g = new Guide().Open();
        g.Asked.Clear();
        g.Show(g.Request with { List = new() { CollectionId = "kids" } });
        Assert.Equal(["-1 0 in=kids"], g.Asked);
        Assert.Equal(0, g.View.FirstRow);
    }

    // ---- what is selected --------------------------------------------------------------------------------------------

    [Fact]
    public void TheSelectionFollowsWhatIsOnUntilTheViewerPicks()
    {
        using var g = new Guide().Open();
        g.H.Advance(TimeSpan.FromMinutes(61));
        g.View.Tick();
        Assert.Equal("Title ch-70@1", g.Title);
        var row = g.View.State.Sheet!.RowOf("ch-71")!;
        g.View.Select(row, row.CellAt(T0 + 2 * Hour)!);
        Assert.Equal("Title ch-71@2", g.Title);
        g.H.Advance(TimeSpan.FromMinutes(180));
        g.View.Tick();
        Assert.Equal("Title ch-71@2", g.Title);
    }

    [Fact]
    public void APickStaysWhileItsTimeIsNotHeldAndIsItselfAgainWhenItIsBack()
    {
        using var g = new Guide().Open();
        var row = g.View.State.Sheet!.RowOf("ch-70")!;
        var picked = row.CellAt(T0 + Hour)!;
        g.View.Select(row, picked);
        // Days on: other time is held, and the details still tell of the pick.
        g.See(72 * Hour);
        g.Rest();
        Assert.False(g.View.State.Sheet!.BlockAt(70)!.Held.Contains(picked.StartMs));
        Assert.Equal("Title ch-70@1", g.Title);
        Assert.Equal("Title ch-70@1", g.View.Details.Panel!.Heading);
        g.See(0);
        g.Rest();
        Assert.Same(g.View.State.Sheet!.RowOf("ch-70"), g.View.Selected!.Row);
    }

    [Fact]
    public void WithNothingPickedTheDetailsKeepWhatIsOnWhileTheViewerLooksDaysAhead()
    {
        using var g = new Guide().Open();
        g.See(72 * Hour);
        g.Rest();
        Assert.Equal("Title ch-70@0", g.Title);
    }

    [Fact]
    public void ADefaultOutsideTheNewListDoesNotFollowTheViewerDaysAhead()
    {
        using var g = new Guide().Open();
        g.See(72 * Hour);
        g.Rest();
        Assert.Equal("Title ch-70@0", g.Title);
        g.Total = 20;
        g.Show(g.Request with { List = new() { CollectionId = "kids" } });
        g.Rest();
        Assert.Equal(20, g.View.State.Sheet!.Total);
        Assert.Null(g.View.Selected);
        Assert.Null(g.View.Details.Panel);
    }

    [Fact]
    public void WhenTheScheduleChangesUnderAPickWhatIsOnAtItsTimeTakesItsPlace()
    {
        using var g = new Guide().Open();
        var row = g.View.State.Sheet!.RowOf("ch-70")!;
        g.View.Select(row, row.CellAt(T0 + Hour)!);
        g.Kept = "-new";
        g.H.Event("tv.guide_changed", "rev");
        g.H.Pump();
        g.Rest();
        Assert.Equal("Title ch-70-new@1", g.Title);
    }

    [Fact]
    public void AFilterThatLeavesThePickOutShowsAnotherChannelAndKeepsThePickForItsEnd()
    {
        using var g = new Guide().Open();
        var row = g.View.State.Sheet!.RowOf("ch-70")!;
        g.View.Select(row, row.CellAt(T0 + Hour)!);
        g.Show(g.Request with { Kind = "news" });
        Assert.True(g.View.IsNarrowed);
        Assert.Equal((2, "Title ch-4@1"), (g.View.State.Sheet!.Total, g.Title));
        g.Show(g.Request with { Kind = null });
        Assert.Equal("Title ch-70@1", g.Title);
    }

    // ---- where the view is ---------------------------------------------------------------------------------------------

    [Fact]
    public void AJumpMovesTheSelectionToThatTimeOnItsChannel()
    {
        using var g = new Guide().Open();
        var jump = g.View.Jumps[1];
        Assert.Equal(T0 + 3 * Hour, jump.StartMs);
        g.View.JumpTo(jump.StartMs);
        g.H.Pump();
        g.Arrive();
        Assert.Equal((GuideMode.Jump, (long?)jump.StartMs, (long?)jump.StartMs), (g.View.Mode, g.View.JumpedTo, g.View.Go.ToMs));
        Assert.Equal("Title ch-70@3", g.Title);
        Assert.Equal("ch-70", g.View.Reveal!.Value.ChannelId);

        // A pixel or two off is still there. Scrolled on it is nowhere in particular, and the selection stays.
        g.See(3 * Hour + 20_000);
        Assert.Equal(GuideMode.Jump, g.View.Mode);
        g.See(5 * Hour);
        Assert.Equal((GuideMode.Free, null), (g.View.Mode, g.View.JumpedTo));
        Assert.Equal("Title ch-70@3", g.Title);
        // Back where Now would put it, it follows the clock again.
        g.See(-20 * Minute);
        Assert.Equal(GuideMode.Now, g.View.Mode);
    }

    [Fact]
    public void QuickJumpsSelectTheAdvertisedInstantNotTheRulerStart()
    {
        var zone = TimeZoneInfo.CreateCustomTimeZone("Quarter", TimeSpan.FromMinutes(345), "Quarter", "Quarter");
        using var g = new Guide { ProgramOffsetMinutes = 15 };
        g.Open(g.Request with { Zone = zone });
        foreach (var jump in g.View.Jumps)
        {
            g.View.JumpTo(jump);
            g.Arrive();
            g.Rest();
            Assert.Equal(jump.AtMs - 15 * Minute, g.View.Go.ToMs);
            Assert.Equal(jump.AtMs, g.View.JumpedTo);
            Assert.Equal(jump.AtMs, g.View.Day.ToUnixTimeMilliseconds());
            Assert.Equal(jump.AtMs, g.View.Selected!.Cell.Program!.StartAt.ToUnixTimeMilliseconds());
        }
    }

    [Fact]
    public void AJumpFarAheadPicksItsProgramOnceItIsReadAndKeepsTheDetailsMeanwhile()
    {
        using var g = new Guide().Open();
        g.Fails = asked => asked.StartsWith("47 ", StringComparison.Ordinal);
        g.View.JumpTo(T0 + 48 * Hour);
        g.H.Pump();
        g.Arrive();
        Assert.Equal("Title ch-70@0", g.View.Details.Panel!.Heading);
        // It never came: the details go back to the guide's own choice.
        g.H.Advance(11);
        Assert.Equal("Title ch-70@0", g.Title);

        g.Fails = _ => false;
        g.View.JumpTo(T0 + 72 * Hour);
        g.H.Pump();
        g.Arrive();
        g.Rest();
        Assert.Equal("Title ch-70@72", g.Title);
        Assert.Equal("Title ch-70@72", g.View.Details.Panel!.Heading);
    }

    [Fact]
    public void EarlierAndLaterMoveThreeHoursAndStopAtTheEndsOfTheSchedule()
    {
        using var g = new Guide().Open();
        g.View.Shift(1);
        Assert.Equal(T0 + 150 * Minute, g.View.Go.ToMs);
        g.Arrive();
        Assert.False(g.View.AtEarliest || g.View.AtLatest);
        g.View.JumpTo(g.View.Frame.MinMs - Hour);
        g.Arrive();
        Assert.True(g.View.AtEarliest);
        Assert.Equal(g.View.Frame.MinMs, g.View.Go.ToMs);
        g.View.JumpTo(long.MaxValue / 2);
        g.Arrive();
        Assert.True(g.View.AtLatest);
        Assert.Equal(g.View.Frame.MaxMs - 2 * Hour, g.View.Go.ToMs);
    }

    [Fact]
    public void LeftOpenTheGuideStaysWithTheClockUnlessTheViewerScrolledAway()
    {
        using var g = new Guide().Open();
        var went = g.View.Go.Number;
        g.H.Advance(TimeSpan.FromMinutes(80));
        g.View.Tick();
        Assert.Equal(went, g.View.Go.Number);
        // Now ran off the right edge.
        g.H.Advance(TimeSpan.FromMinutes(11));
        g.View.Tick();
        Assert.Equal((went + 1, null, GuideMode.Now), (g.View.Go.Number, g.View.Go.ToMs, g.View.Mode));
        g.Arrive();

        g.See(6 * Hour);
        g.H.Advance(TimeSpan.FromHours(9));
        g.View.Tick();
        Assert.Equal((went + 1, GuideMode.Free), (g.View.Go.Number, g.View.Mode));
    }

    [Fact]
    public void TheDayIsTodayWhileNowIsOnScreenAndElseTheOneTheViewIsOn()
    {
        using var g = new Guide().Open();
        Assert.Equal(g.View.Now, g.View.Day);
        var tomorrow = g.View.Jumps.Single(jump => jump.IsTomorrow);
        g.View.JumpTo(tomorrow.StartMs);
        g.Arrive();
        Assert.Equal(TvTestClock.Start.Date.AddDays(1), g.View.Day.UtcDateTime);
        g.See(48 * Hour);
        Assert.Equal(TvTestClock.Start.AddHours(49), g.View.Day);
    }

    // ---- searches ------------------------------------------------------------------------------------------------------

    [Fact]
    public void ASearchIsSentOnceTypingPausesAndTheListIsWhereItWasWhenItEnds()
    {
        using var g = new Guide().Open();
        g.View.SeeRows(64, 74);
        g.Rest();
        g.Asked.Clear();
        foreach (var typed in new[] { "n", "ne", "news " })
        {
            g.Show(g.Request with { Search = typed });
            g.H.Advance(.1);
        }
        Assert.False(g.View.IsNarrowed);
        g.H.Advance(.2);
        Assert.Equal(["-1 0 q=news"], g.Asked);
        Assert.Equal((true, 2, 0), (g.View.IsSearching, g.View.State.Sheet!.Total, g.View.FirstRow));
        g.View.SeeRows(0, 1);
        g.Asked.Clear();
        // Emptied it is gone at once, and the rows are those the viewer was at.
        g.Show(g.Request with { Search = "" });
        Assert.Equal((false, 200, 64), (g.View.IsNarrowed, g.View.State.Sheet!.Total, g.View.FirstRow));
        Assert.Empty(g.Asked);
    }

    [Fact]
    public void WhatASearchFindsFurtherOnIsOfferedAndGoneTo()
    {
        using var g = new Guide { Finds = row => row == 7, Matched = $$""","matched":{"by":"upcoming","program_title":"Late news","program_id":"p","program_start_at":"{{TvJson.At(TvTestClock.Start.AddHours(30))}}","program_end_at":"{{TvJson.At(TvTestClock.Start.AddHours(31))}}"}""" };
        g.Open(new() { Ready = true, Search = "news" });
        var match = Assert.Single(g.View.Matches);
        Assert.Equal(("Late news", "ch-7"), (match.Title, match.Channel.Id));
        g.View.Show(match);
        g.H.Pump();
        Assert.Equal(((long?)(T0 + 30 * Hour), "ch-7"), (g.View.Go.ToMs, g.View.Reveal!.Value.ChannelId));
        g.Arrive();
        g.Rest();
        Assert.Equal("Title ch-7@30", g.Title);
    }

    [Fact]
    public void ASearchTheServerRefusesIsTheGuidesFailure()
    {
        using var g = new Guide { Fails = asked => asked.Contains("q=", StringComparison.Ordinal) };
        g.Open(new() { Ready = true, Search = "%%" });
        Assert.True(TvProblems.IsSearchRefused(g.View.State.Error));
        g.Show(g.Request with { Search = "" });
        Assert.Null(g.View.State.Error);
        Assert.Equal(200, g.View.State.Sheet!.Total);
    }

    // ---- an address with a program ---------------------------------------------------------------------------------------

    [Fact]
    public async Task ANewTargetOnARetainedGuideSupersedesAnUnfinishedLookup()
    {
        using var g = new Guide { Total = 16_000 };
        g.Open();
        g.View.Deactivate();
        var respond = g.H.Respond;
        var held = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        g.H.Respond = request => request.Query.GetValueOrDefault("around") == "ch-4000" ? held.Task : respond(request);
        g.Show(g.Request with { TargetChannelId = "ch-4000", TargetAt = TvTestClock.Start.AddHours(12) });
        g.View.Activate();
        var delayed = Assert.Single(g.H.Requests, request => request.Query.GetValueOrDefault("around") == "ch-4000");
        g.Show(g.Request with { TargetChannelId = "ch-8000", TargetAt = TvTestClock.Start.AddHours(26) });
        g.Rest();
        Assert.Equal("Title ch-8000@26", g.Title);
        held.SetResult(await respond(delayed));
        await g.H.Rest();
        Assert.Equal(8000, g.View.OpeningRow);
        Assert.Equal("Title ch-8000@26", g.Title);
        g.Show(g.Request with { TargetChannelId = "ch-12000" });
        g.Rest();
        Assert.Equal("Title ch-12000@26", g.Title);
    }

    [Fact]
    public void SearchingAfterScrollingAwayDoesNotReopenTheProgram()
    {
        using var g = new Guide().Open(new() { Ready = true, TargetChannelId = "ch-120", TargetAt = TvTestClock.Start.AddHours(26) });
        g.Rest();
        Assert.Equal("Title ch-120@26", g.Title);
        g.See(48 * Hour);
        g.View.SeeRows(64, 74);
        g.Rest();
        var before = (g.View.Go, g.View.Reveal);
        g.Asked.Clear();
        g.Show(g.Request with { Search = "news" });
        g.H.Advance(.3);
        Assert.True(g.View.IsSearching);
        Assert.Equal(before, (g.View.Go, g.View.Reveal));
        g.Show(g.Request with { Search = "" });
        Assert.Equal(before, (g.View.Go, g.View.Reveal));
        Assert.Equal((GuideMode.Free, 64), (g.View.Mode, g.View.FirstRow));
        Assert.DoesNotContain("place ch-120", g.Asked);
    }

    [Fact]
    public void RetryResolvesAFailedProgramPositionBeforeConsumingTheAddress()
    {
        using var g = new Guide { Total = 2000 }.Open();
        g.Fails = asked => asked == "place ch-1600";
        g.Show(g.Request with { TargetChannelId = "ch-1600", TargetAt = TvTestClock.Start.AddHours(12) });
        Assert.NotNull(g.View.State.Error);
        Assert.Null(g.View.Reveal);
        g.H.Advance(11);
        g.Fails = _ => false;
        g.View.Retry();
        g.H.Pump();
        g.Arrive();
        g.Rest();
        Assert.Null(g.View.State.Error);
        Assert.Equal(2, g.Asked.Count(asked => asked == "place ch-1600"));
        Assert.Equal(1600, g.View.Reveal?.Row);
        Assert.Equal("Title ch-1600@12", g.Title);
    }

    [Fact]
    public async Task ATargetLookupAndItsRetryHideThePreviousSearch()
    {
        using var g = new Guide { Finds = row => row == 4, Matched = $$""","matched":{"by":"upcoming","program_title":"Old","program_id":"p","program_start_at":"{{TvJson.At(TvTestClock.Start.AddHours(3))}}","program_end_at":"{{TvJson.At(TvTestClock.Start.AddHours(4))}}"}""" };
        g.Open(new() { Ready = true, Search = "old" });
        Assert.Single(g.View.Matches);
        Assert.NotNull(g.View.Selected);
        var respond = g.H.Respond;
        var held = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        g.H.Respond = request => request.Query.GetValueOrDefault("around") == "ch-7" ? held.Task : respond(request);
        g.Finds = row => row == 7;
        g.Matched = null;
        g.Show(g.Request with { Search = "news", TargetChannelId = "ch-7", TargetAt = TvTestClock.Start.AddHours(1) });
        Pending();
        held.SetResult(TvHarness.Problem(503, "unavailable"));
        await g.H.Until(() => g.View.State.Error != null);
        Assert.Null(g.View.State.Sheet);

        held = new(TaskCreationOptions.RunContinuationsAsynchronously);
        g.View.Retry();
        g.H.Pump();
        Pending();
        var lookup = g.H.Requests.Last(request => request.Query.GetValueOrDefault("around") == "ch-7");
        held.SetResult(await respond(lookup));
        await g.H.Until(() => g.View.State.Sheet != null);
        Assert.Equal("Title ch-7@1", g.Title);

        void Pending()
        {
            Assert.True(g.View.State is { IsPending: true, Sheet: null, Error: null });
            Assert.Empty(g.View.Matches);
            Assert.Null(g.View.Selected);
            Assert.Null(g.View.Details.Panel);
        }
    }

    [Fact]
    public async Task AbandoningAHeldDestinationDoesNotShowAllWhileFavoritesIsOpening()
    {
        using var g = new Guide().Open();
        Assert.NotNull(g.View.Selected);
        var respond = g.H.Respond;
        var target = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var opening = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        g.H.Respond = request => request.Query.GetValueOrDefault("around") switch
        {
            "ch-7" => target.Task,
            "ch-70" => opening.Task,
            _ => respond(request),
        };
        var original = g.Request;
        g.Show(original with { List = new() { CollectionId = "kids" }, TargetChannelId = "ch-7", TargetAt = TvTestClock.Start.AddHours(1) });
        Assert.Null(g.View.State.Sheet);
        g.Show(original with { List = new() { FavoritesOnly = true } });
        var lookup = Assert.Single(g.H.Requests, r => r.Query.GetValueOrDefault("around") == "ch-70" && r.Query.ContainsKey("favorites_only"));
        Assert.True(g.View.State is { IsPending: true, Sheet: null });
        Assert.Null(g.View.Selected);
        Assert.Null(g.View.Details.Panel);
        target.SetResult(await respond(Assert.Single(g.H.Requests, r => r.Query.GetValueOrDefault("around") == "ch-7")));
        opening.SetResult(await respond(lookup));
        await g.H.Until(() => g.View.State.Sheet != null);
        Assert.Equal(g.Request.List.Key, g.View.State.ListKey);
        Assert.Null(g.View.Reveal);
    }

    [Fact]
    public async Task AbandoningADestinationRedrawsTheSameSheetWhenItsOrdinaryPositionArrives()
    {
        using var g = new Guide().Open();
        // Changing collections loads the list without asking for ch-70's position in it.
        var list = g.Request with { List = new() { CollectionId = "kids" } };
        g.Show(list);
        var sheet = g.View.State.Sheet;
        Assert.NotNull(sheet);
        var title = g.Title;
        Assert.NotNull(title);
        var respond = g.H.Respond;
        var target = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var opening = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        g.H.Respond = request => request.Query.GetValueOrDefault("around") switch
        {
            "ch-7" => target.Task,
            "ch-70" => opening.Task,
            _ => respond(request),
        };
        g.Show(list with { TargetChannelId = "ch-7", TargetAt = TvTestClock.Start.AddHours(1) });
        var abandoned = Assert.Single(g.H.Requests, r => r.Query.GetValueOrDefault("around") == "ch-7");
        g.Show(list);
        var lookup = Assert.Single(g.H.Requests, r => r.Query.GetValueOrDefault("around") == "ch-70" && r.Query.GetValueOrDefault("collection_id") == "kids");
        Assert.Null(g.View.State.Sheet);
        Assert.Null(g.View.Selected);
        Assert.Null(g.View.Details.Panel);
        var before = g.Changes;
        opening.SetResult(await respond(lookup));
        await g.H.Until(() => g.View.State.Sheet != null);
        Assert.Same(sheet, g.View.State.Sheet);
        Assert.True(g.Changes > before);
        Assert.Equal(title, g.Title);
        Assert.Equal(title, g.View.Details.Panel!.Heading);
        target.SetResult(await respond(abandoned));
        await g.H.Rest();
        Assert.Null(g.View.Reveal);
    }

    [Fact]
    public async Task APositionInvalidatedBeforeHidingIsRefreshedOnReturn()
    {
        using var g = new Guide { Total = 2000, Finds = row => row % 2 == 0 };
        var respond = g.H.Respond;
        var held = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        g.H.Respond = request => request.Query.GetValueOrDefault("around") == "ch-1600" ? held.Task : respond(request);
        g.Open(new() { Ready = true, Kind = "news", TargetChannelId = "ch-1600", TargetAt = TvTestClock.Start.AddHours(12) });
        var lookup = Assert.Single(g.H.Requests, request => request.Query.GetValueOrDefault("around") == "ch-1600");
        var place = g.H.Reads.PlaceOf(new() { Kind = "news" }, "ch-1600");
        g.H.Reads.Apply(TvFrameKind.Event, "tv.collections_changed", null);
        g.H.Reads.WindowShown = false;
        held.SetResult(await respond(lookup));
        await g.H.Until(() => place.State is { IsFetching: false, IsInvalidated: true, Data: not null });
        g.H.Pump();
        Assert.Null(g.View.Reveal);
        Assert.Single(g.H.Requests, request => request.Query.GetValueOrDefault("around") == "ch-1600");
        g.Finds = row => row % 8 == 0;
        g.H.Respond = respond;
        g.H.Reads.WindowShown = true;
        await g.H.Until(() => g.View.Reveal != null);
        Assert.Equal(200, g.View.Reveal?.Row);
        Assert.Equal(2, g.Asked.Count(asked => asked == "place ch-1600"));
    }

    [Fact]
    public async Task APositionThatExpiresInTheDispatcherQueueIsReadAgainBeforeTheJump()
    {
        using var g = new Guide { Total = 2000, Finds = row => row % 2 == 0 };
        var respond = g.H.Respond;
        var held = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        g.H.Respond = request => request.Query.GetValueOrDefault("around") == "ch-1600" ? held.Task : respond(request);
        g.Open(new() { Ready = true, Kind = "news", TargetChannelId = "ch-1600", TargetAt = TvTestClock.Start.AddHours(12) });
        var lookup = Assert.Single(g.H.Requests, request => request.Query.GetValueOrDefault("around") == "ch-1600");
        var place = g.H.Reads.PlaceOf(new() { Kind = "news" }, "ch-1600");
        var answer = place.GetAsync();
        held.SetResult(await respond(lookup));
        Assert.Equal(800, (await answer).Row);
        g.H.Time.Advance(TimeSpan.FromSeconds(61), () => { });
        Assert.Null(g.View.Reveal);
        g.Finds = row => row % 8 == 0;
        g.H.Respond = respond;
        await g.H.Until(() => g.View.Reveal != null);
        g.Rest();
        Assert.Equal(2, g.Asked.Count(asked => asked == "place ch-1600"));
        Assert.Equal(200, g.View.Reveal?.Row);
        Assert.Equal("Title ch-1600@12", g.Title);
    }

    [Fact]
    public void ANewProgramAddressUsesItsSearchBeforeLookingUpTheRow()
    {
        using var g = new Guide { Total = 2000, Finds = row => row % 2 == 0 };
        g.Open(new() { Ready = true, Search = "old" });
        g.Show(g.Request with { Search = "news", TargetChannelId = "ch-1600", TargetAt = TvTestClock.Start.AddHours(12) });
        g.Rest();
        var lookup = Assert.Single(g.H.Requests, request => request.Query.GetValueOrDefault("around") == "ch-1600");
        Assert.Equal("news", lookup.Query["q"]);
        Assert.Equal(800, g.View.Reveal?.Row);
        Assert.Equal("Title ch-1600@12", g.Title);
    }

    [Fact]
    public void ChangingTheSearchReplacesAFailedLookupButNotAConsumedTarget()
    {
        using var g = new Guide { Total = 2000, Finds = row => row % 2 == 0 };
        g.Fails = asked => asked == "place ch-1600";
        g.Open(new() { Ready = true, Search = "old", TargetChannelId = "ch-1600", TargetAt = TvTestClock.Start.AddHours(12) });
        Assert.NotNull(g.View.State.Error);
        g.Fails = _ => false;
        g.Show(g.Request with { Search = "" });
        g.Rest();
        Assert.Null(g.View.State.Error);
        Assert.Equal(1600, g.View.Reveal?.Row);
        Assert.Equal("Title ch-1600@12", g.Title);
        g.Show(g.Request with { Search = "news" });
        g.Rest();
        Assert.Equal(2, g.Asked.Count(asked => asked == "place ch-1600"));
    }

    [Fact]
    public async Task AStalePositionDoesNotConsumeTheTargetDuringRefreshOrOnFailure()
    {
        using var g = new Guide { Total = 2000, Finds = row => row % 2 == 0 };
        var place = g.H.Reads.PlaceOf(new() { Kind = "news" }, "ch-1600");
        Assert.Equal(800, (await place.GetAsync()).Row);
        g.H.Advance(61);
        g.Finds = row => row % 8 == 0;
        var respond = g.H.Respond;
        var held = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        g.H.Respond = request => request.Query.GetValueOrDefault("around") == "ch-1600" ? held.Task : respond(request);
        g.Open(new() { Ready = true, Kind = "news", TargetChannelId = "ch-1600", TargetAt = TvTestClock.Start.AddHours(12) });
        Assert.True(place.State.IsFetching);
        Assert.Null(g.View.Reveal);
        held.SetResult(TvHarness.Problem(503, "unavailable"));
        await g.H.Until(() => g.View.State.Error != null);
        Assert.Null(g.View.Reveal);
        Assert.Equal(800, place.State.Data?.Row);

        g.H.Respond = respond;
        g.View.Retry();
        g.H.Pump();
        g.Arrive();
        g.Rest();
        Assert.Null(g.View.State.Error);
        Assert.Equal(200, g.View.Reveal?.Row);
        Assert.Equal("Title ch-1600@12", g.Title);
    }

    [Fact]
    public void ATypeFilteredTargetOpensAtItsFilteredPosition()
    {
        using var g = new Guide { Total = 2000, Finds = row => row % 2 == 0 };
        g.Open(new() { Ready = true, Kind = "news", TargetChannelId = "ch-1600", TargetAt = TvTestClock.Start.AddHours(12) });
        g.Rest();
        Assert.Equal(800, g.View.OpeningRow);
        Assert.Equal(800, g.View.State.Sheet!.IndexOf("ch-1600"));
        Assert.Equal("Title ch-1600@12", g.Title);
    }

    [Fact]
    public void AnAddressWithAProgramOpensAtItOnceAndIsLeftByTheNextJump()
    {
        using var g = new Guide();
        var left = 0;
        g.View.TargetLeft += () =>
        {
            left++;
            g.View.Show(g.Request = g.Request with { TargetChannelId = null, TargetAt = null });
        };
        g.Open(new() { ChannelId = "ch-70", TargetChannelId = "ch-120", TargetAt = TvTestClock.Start.AddHours(26) });
        g.Rest();
        Assert.Equal(((int?)120, "Title ch-120@26"), (g.View.OpeningRow, g.Title));
        Assert.DoesNotContain("place ch-70", g.Asked);
        var went = g.View.Go;
        Assert.Equal(T0 + 26 * Hour, went.ToMs);
        // Shown once: the page drawing again does not take the viewer back.
        g.See(30 * Hour);
        g.Show();
        Assert.Equal(went, g.View.Go);
        g.View.JumpTo(null);
        g.H.Pump();
        g.Arrive();
        g.Rest();
        Assert.Equal((1, GuideMode.Now, "Title ch-120@0"), (left, g.View.Mode, g.Title));
    }

    // ---- the details ---------------------------------------------------------------------------------------------------

    [Fact]
    public void TheDetailsAskOnlyWhileTheyAreShownAndForWhatTheyComeToRestOn()
    {
        using var g = new Guide().Open();
        g.Rest();
        Assert.DoesNotContain(g.Asked, asked => asked.StartsWith("program ", StringComparison.Ordinal));
        g.View.Details.IsShown = true;
        g.H.Pump();
        Assert.Contains("program ch-70@0", g.Asked);
        Assert.Equal("What it is about.", g.View.Details.About);

        var row = g.View.State.Sheet!.RowOf("ch-70")!;
        for (var hour = 1; hour <= 3; hour++)
        {
            g.View.Select(row, row.CellAt(T0 + hour * Hour)!);
            g.H.Advance(.1);
        }
        g.H.Advance(.2);
        Assert.Equal(["program ch-70@0", "program ch-70@3"], g.Asked.Where(asked => asked.StartsWith("program ", StringComparison.Ordinal)));
    }

    [Fact]
    public void ARunOfShortProgramsNamesWhatPlaysWhileItIsOnAir()
    {
        using var g = new Guide().Open(new() { ChannelId = "ch-3", Ready = true });
        Assert.Equal(20, g.View.Details.Panel!.BlockCount);
        Assert.DoesNotContain("now on ch-3", g.Asked);
        g.View.Details.IsShown = true;
        g.H.Pump();
        Assert.Contains("now on ch-3", g.Asked);
        Assert.Equal("Title clip", g.View.Details.Panel!.Playing!.Program.Title);
        // A later run is not asked about.
        var row = g.View.State.Sheet!.RowOf("ch-3")!;
        g.View.Select(row, row.CellAt(T0 + 2 * Hour)!);
        g.H.Pump();
        Assert.Null(g.View.Details.Panel!.Playing);
    }

    // ---- coming and going ----------------------------------------------------------------------------------------------

    [Fact]
    public void AGuideNobodySeesReadsNothingAndGoesOnWhereItWas()
    {
        using var g = new Guide().Open();
        g.Rest();
        var sheet = g.View.State.Sheet;
        g.View.Deactivate();
        g.Asked.Clear();
        g.H.Event("tv.guide_changed", "rev");
        g.H.Advance(400);
        Assert.Empty(g.Asked);
        Assert.Same(sheet, g.View.State.Sheet);
        Assert.False(g.View.IsOutdated);
        g.View.Activate();
        g.H.Pump();
        Assert.Contains("-1 50", g.Asked);
        g.View.Deactivate();
        g.H.Advance(TimeSpan.FromHours(7));
        Assert.True(g.View.IsOutdated);
    }

    [Fact]
    public void ManyAnswersInOneCallAreOneChange()
    {
        using var g = new Guide().Open();
        var changes = g.Changes;
        g.View.JumpTo(T0 + 2 * Hour);
        Assert.Equal(changes + 1, g.Changes);
        // A scroll that crosses no half hour changes nothing the page draws.
        g.See(2 * Hour + 1_000);
        changes = g.Changes;
        g.See(2 * Hour + 2_000);
        Assert.Equal(changes, g.Changes);
    }
}
