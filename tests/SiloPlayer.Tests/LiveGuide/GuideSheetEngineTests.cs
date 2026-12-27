using System.Globalization;
using SiloPlayer.Core.Services.Tv;

namespace SiloPlayer.Tests.LiveGuide;

/// <summary>What the Full Guide reads and draws as the view moves and the lineup changes (WebUI <c>useGuideSheet.test.tsx</c>).</summary>
public sealed class GuideSheetEngineTests
{
    private const long Minute = 60_000, Hour = 60 * Minute;
    private static readonly long T0 = TvTestClock.Start.ToUnixTimeMilliseconds();
    /// <summary>The stretch the guide opens on, and the one after it.</summary>
    private const string First = "17:00", Second = "23:00";
    private static readonly TvListFilter News = new() { Search = "news" };
    private static readonly TvListFilter Kids = new() { CollectionId = "kids" };

    /// <summary>A guide read as the server saw it, and the lineup it answers for.</summary>
    private sealed record Ask(string Start, int Offset, string Revision, bool IsSearch);

    /// <summary>A server's guide over a lineup of many channels, and an engine that shows two hours of it.</summary>
    private sealed class Guide : IDisposable
    {
        public readonly TvHarness H = new() { Revision = "rev" };
        public readonly List<Ask> Asked = [];
        public readonly List<string> Placed = [];
        public int Total = 16_000;
        /// <summary>Channels put on top of the lineup in "rev-2" (taken from it when negative), and taken from its end.</summary>
        public int Added, Cut;
        public Func<Ask, string?> RevisionFor = _ => null;
        public Func<Ask, Task?> Hold = _ => null;
        public Func<Ask, (int Status, string Type)?> Fails = _ => null;
        public Func<string?> Search = () => null;
        public bool Partial;
        public Task PlaceGate = Task.CompletedTask;
        /// <summary>The cells of a row by its place; nothing scheduled when it says none.</summary>
        public Func<int, string?> Cells = _ => null;
        public readonly GuideSheetEngine Engine;
        /// <summary>Lineups that stood side by side in a sheet, and sheets of a lineup that came without the move that belongs to them.</summary>
        public readonly List<string> Wrong = [];
        public bool Moves;
        public int Changes;

        public Guide(bool heard = true)
        {
            H.Respond = Answer;
            if (heard) H.Snapshot("rev");
            Engine = new(H.Reads, GuideFrame.At(H.Reads.Clock.Now), H.Post);
            Engine.Changed += () =>
            {
                Changes++;
                var lineups = Engine.Current.Sheet?.Blocks.Select(block => block.LineupRevision).Distinct().ToList() ?? [];
                if (lineups.Count > 1) Wrong.Add(string.Join('+', lineups));
                if (Moves && lineups.Contains("rev-2") && Engine.Current.Moved == null) Wrong.Add("not moved");
            };
        }

        private int Length(string revision) => Total + (revision == "rev-2" ? Added - Cut : 0);

        private async Task<HttpResponseMessage> Answer(TvRequest request)
        {
            if (request.Method != HttpMethod.Get) return new(System.Net.HttpStatusCode.NoContent);
            if (request.Path.EndsWith("/tv/channels"))
            {
                var around = request.Query["around"];
                Placed.Add(around);
                await PlaceGate;
                var row = int.Parse(around[3..]) + (H.Revision == "rev-2" ? Added : 0);
                if (row < 0 || row >= Length(H.Revision)) return TvHarness.Problem(404, "not_found");
                return TvHarness.Json($$"""{"items":[{{TvJson.Channel(around)}}],"page":{"has_more":false},"position":{"offset":{{row}},"total":{{Length(H.Revision)}}},"lineup_revision":"{{H.Revision}}"}""");
            }
            if (!request.Path.EndsWith("/tv/guide")) return TvHarness.Json("""{"state":"available","allowed":true}""");

            var start = DateTimeOffset.Parse(request.Query["start"], CultureInfo.InvariantCulture).ToString("d HH:mm", CultureInfo.InvariantCulture);
            // The day is said for any but the first.
            var ask = new Ask(start.StartsWith("2 ") ? start[2..] : start, request.Offset, H.Revision, request.Query.ContainsKey("q"));
            ask = ask with { Revision = RevisionFor(ask) ?? H.Revision };
            // Multiple freed slots can start queued requests on different threads at the same time.
            lock (Asked) Asked.Add(ask);
            var (search, partial) = (Search(), Partial);
            if (Hold(ask) is { } gate) await gate;
            if (Fails(ask) is { } failure) return TvHarness.Problem(failure.Status, failure.Type);
            var kids = request.Query.ContainsKey("collection_id");
            var total = kids ? 120 : Length(ask.Revision);
            var added = ask.Revision == "rev-2" ? Added : 0;
            var empty = $$"""{"start_at":"{{request.Query["start"]}}","end_at":"{{request.Query["end"]}}","status":"unavailable","reason":"no_program"}""";
            var rows = Enumerable.Range(ask.Offset, Math.Clamp(total - ask.Offset, 0, 50)).Select(row =>
            {
                var id = kids ? "kid-" + row : row < added ? "new-" + row : "ch-" + (row - added);
                return $$"""{"channel":{{TvJson.Channel(id)}},"cells":[{{Cells(row) ?? empty}}]}""";
            });
            return TvHarness.Json($$"""
                {"items":[{{string.Join(',', rows)}}],"page":{"has_more":false},"position":{"offset":{{ask.Offset}},"total":{{total}}},"lineup_revision":"{{ask.Revision}}",
                 "start":"{{request.Query["start"]}}","end":"{{request.Query["end"]}}","server_time":"{{TvJson.At(H.Time.GetUtcNow())}}","timezone":"UTC","utc_offsets":[]
                 {{(search == null ? "" : $",\"search_revision\":\"{search}\"")}}{{(partial ? ",\"search_partial\":true" : "")}}}
                """);
        }

        public Guide Open(TvListFilter? filter = null, int? row = null)
        {
            Engine.Show(filter ?? TvListFilter.Everything, 2 * Hour, row);
            H.Pump();
            return this;
        }

        public GuideSheet Sheet => Engine.Current.Sheet!;
        public string? Row(int row) => Engine.Current.Sheet?.RowAt(row)?.Channel.Id;
        public IEnumerable<int> Offsets => Asked.Select(ask => ask.Offset);
        /// <summary>Lets the view settle and rest, so what is read ahead is read.</summary>
        public void Idle() => H.Advance(2);
        public void SeeRows(int from, int to) { Engine.SeeRows(from, to); H.Pump(); }
        public void See(long from) { Engine.See(new(from, from + 2 * Hour)); H.Pump(); }

        /// <summary>The viewer at some rows of a lineup of <paramref name="total"/>, read and at rest.</summary>
        public Guide At(int total, int from, int to)
        {
            Total = total;
            Open();
            Idle();
            SeeRows(from, to);
            Idle();
            Assert.Equal("ch-" + from, Row(from));
            Asked.Clear();
            return this;
        }

        public void LineupMoves()
        {
            H.Revision = "rev-2";
            H.Event("tv.collections_changed", "rev-2");
            H.Pump();
        }

        public void Dispose()
        {
            Engine.Dispose();
            H.Dispose();
            Assert.Empty(Wrong);
        }
    }

    private static TaskCompletionSource Gate() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    // ---- what is read --------------------------------------------------------------------------------------------

    [Fact]
    public void ALineupOfSixteenThousandOpensWithOneReadLaidOutFromItsLength()
    {
        using var g = new Guide().Open();
        Assert.Equal([new Ask(First, 0, "rev", false)], g.Asked);
        Assert.Equal((16_000, 50), (g.Sheet.Total, g.Sheet.Rows.Count()));
        Assert.Equal(("ch-49", null), (g.Row(49), g.Row(50)));
        Assert.False(g.Engine.Current.IsPending);
        // The page asked for is what the list needs and no more.
        Assert.Equal("50", g.H.Requests[^1].Query["limit"]);
        Assert.Equal("summary", g.H.Requests[^1].Query["include"]);

        // Once it rests: two blocks below and the stretch after, and then nothing more.
        g.Idle();
        Assert.Equal([(First, 0), (First, 50), (First, 100), (Second, 0)], g.Asked.Select(ask => (ask.Start, ask.Offset)));
        g.H.Advance(30);
        Assert.Equal(4, g.Asked.Count);
    }

    [Fact]
    public void ItOpensAtTheRowOfTheChannelWatchedLast()
    {
        using var g = new Guide().Open(row: 8_000);
        Assert.Equal([7_950, 8_000], g.Offsets);
        Assert.Equal("ch-8000", g.Row(8_000));
        Assert.Equal(7_990, g.Engine.FirstRow);
    }

    [Fact]
    public void AJumpDownTheListReadsItsBlockAndNoneBetween()
    {
        using var g = new Guide().Open();
        g.Idle();
        g.Asked.Clear();
        g.SeeRows(8_000, 8_010);
        Assert.Equal([8_000], g.Offsets);
        Assert.Equal(("ch-8000", null), (g.Row(8_000), g.Row(0)));
        // Moving down, more is read below than above.
        g.Idle();
        Assert.Equal([8_050, 7_950, 8_100], g.Asked.Skip(1).Where(ask => ask.Start == First).Select(ask => ask.Offset));
    }

    [Theory]
    [InlineData(33)]
    [InlineData(150)]
    public void AHeldKeyReadsWhereItStops(int stepMs)
    {
        using var g = new Guide().Open();
        g.Idle();
        g.Asked.Clear();
        for (var step = 1; step <= 90; step++)
        {
            g.See(T0 + step * 30 * Minute);
            g.H.Advance(TimeSpan.FromMilliseconds(stepMs));
        }
        g.H.Advance(TimeSpan.FromMilliseconds(260));
        // Forty-five hours on: the stretches the view stopped across, and none of the seven passed on the way.
        Assert.Equal(["4 11:00"], g.Asked.Select(ask => ask.Start));
        Assert.Equal("ch-0", g.Row(0));
    }

    [Fact]
    public async Task ABlockThatLeftTheScreenBeforeItsTurnIsNotRead()
    {
        using var g = new Guide().Open();
        g.Idle();
        g.Asked.Clear();
        var gate = Gate();
        g.Hold = _ => gate.Task;
        for (var place = 1; place <= 10; place++)
        {
            g.SeeRows(place * 1_000, place * 1_000 + 10);
            g.H.Advance(.3);
        }
        // Four are out at once. Those behind them were left before their turn came.
        Assert.Equal([1_000, 2_000, 3_000, 4_000], g.Offsets);
        g.Hold = _ => null;
        gate.SetResult();
        await g.H.Until(() => g.Row(10_000) != null);
        Assert.Equal([1_000, 2_000, 3_000, 4_000, 10_000], g.Offsets.Take(5));
    }

    [Fact]
    public async Task FourReadsAreOutAtOnceAndTheRestWaitTheirTurn()
    {
        using var g = new Guide().Open();
        var gate = Gate();
        g.Hold = ask => ask.Offset > 0 || ask.Start != First ? gate.Task : null;
        g.SeeRows(1_000, 1_110);
        Assert.Equal([1_000, 1_050, 1_100], g.Offsets.Skip(1));
        g.SeeRows(1_000, 1_260);
        g.H.Advance(.3);
        Assert.Equal([1_000, 1_050, 1_100, 1_150], g.Offsets.Skip(1));
        gate.SetResult();
        await g.H.Until(() => g.Row(1_200) != null && g.Row(1_250) != null);
        Assert.Equal([1_200, 1_250], g.Offsets.Skip(5).Take(2).Order());
    }

    [Fact]
    public void AtMostSixtyFourBlocksAreHeldAndThoseUsedLongestAgoGo()
    {
        using var g = new Guide();
        var most = 0;
        int Held() => g.H.Reads.HeldGuideBlocks(TvListFilter.Everything.Key).Count;
        g.H.Reads.GuideBlocksChanged += () => most = Math.Max(most, Held());
        g.Open();
        for (var place = 1; place <= 30; place++)
        {
            g.SeeRows(place * 500, place * 500 + 10);
            g.Idle();
            Assert.Equal("ch-" + place * 500, g.Row(place * 500));
        }
        Assert.Equal((TvReadCoordinator.GuideBlocksKept, TvReadCoordinator.GuideBlocksKept), (most, Held()));
        g.Asked.Clear();
        // The last place but one is still held; the first is not.
        g.SeeRows(14_500, 14_510);
        Assert.Empty(g.Asked);
        g.H.Advance(1);
        g.Asked.Clear();
        g.SeeRows(0, 10);
        Assert.Equal([0], g.Offsets);
    }

    [Fact]
    public void ADragReadsNothingUntilItIsLetGo()
    {
        using var g = new Guide().Open();
        g.Idle();
        g.Asked.Clear();
        g.Engine.SetDragging(true);
        foreach (var row in new[] { 500, 2_000, 5_000, 9_500 })
        {
            g.SeeRows(row, row + 10);
            g.H.Advance(.03);
        }
        Assert.Empty(g.Asked);
        g.Engine.SetDragging(false);
        g.H.Pump();
        Assert.Equal([9_500], g.Offsets);
        Assert.Equal("ch-9500", g.Row(9_500));
    }

    [Fact]
    public void WhatIsHeldIsDrawnAtOnceWhileTheViewMoves()
    {
        using var g = new Guide().Open();
        g.Idle();
        g.SeeRows(7_500, 7_510);
        g.SeeRows(15_550, 15_560);
        g.H.Advance(.3);
        Assert.Equal(("ch-15550", null), (g.Row(15_550), g.Row(7_500)));
        g.Asked.Clear();
        // In the same turn, before anything settles.
        g.Engine.SeeRows(7_500, 7_510);
        Assert.Equal("ch-7500", g.Row(7_500));
        Assert.Empty(g.Asked);
    }

    [Fact]
    public void TheRowsStayWhenTheViewGoesToAnotherTime()
    {
        using var g = new Guide().Open();
        var gate = Gate();
        g.Hold = _ => gate.Task;
        g.See(T0 + 30 * Hour);
        Assert.Contains("3 23:00", g.Asked.Select(ask => ask.Start));
        // The channels are known; the time held for them is still the old one.
        Assert.Equal("ch-0", g.Row(0));
        Assert.True(g.Sheet.Held.ToMs <= T0 + 30 * Hour);
        Assert.True(g.Engine.Current.IsFetching);
    }

    [Fact]
    public void StretchesBesideOneAnotherAreDrawnAsOneAndLetGoFarFromTheView()
    {
        using var g = new Guide().Open();
        g.See(T0 + 4 * Hour);
        g.H.Advance(.3);
        // 17:00 to 5:00, in one cell.
        Assert.Equal(12 * Hour, g.Sheet.Held.ToMs - g.Sheet.Held.FromMs);
        Assert.Single(g.Sheet.RowAt(0)!.Cells);
        g.Idle();
        g.See(T0 + 9 * Hour);
        g.H.Advance(.3);
        // More than three hours past the first stretch, that one is not drawn; it is held.
        Assert.Equal(T0 + 5 * Hour, g.Sheet.Held.FromMs);
        g.Asked.Clear();
        g.See(T0);
        Assert.Equal(T0 - Hour, g.Sheet.Held.FromMs);
        Assert.Empty(g.Asked);
    }

    // ---- lists ---------------------------------------------------------------------------------------------------

    [Fact]
    public void AnotherListOpensAtItsStartAndTheOneBeforeIsDrawnAtOnceAgain()
    {
        using var g = new Guide().Open();
        g.SeeRows(8_000, 8_010);
        g.Asked.Clear();
        g.Open(Kids);
        Assert.Equal([0], g.Offsets);
        Assert.Equal((120, "kid-0", 0), (g.Sheet.Total, g.Row(0), g.Engine.FirstRow));
        g.Asked.Clear();
        g.Engine.Show(TvListFilter.Everything, 2 * Hour);
        // Before anything is answered or posted.
        Assert.Equal((16_000, "ch-0"), (g.Sheet.Total, g.Row(0)));
        Assert.Empty(g.Asked);
    }

    [Fact]
    public void ASearchStandsAtTheTimeTheListIsAtAndIsPutAwayWhole()
    {
        using var g = new Guide();
        g.See(T0 + 13 * Hour);
        g.Open(News);
        Assert.Equal([new Ask("3 05:00", 0, "rev", true)], g.Asked);
        g.SeeRows(250, 260);
        g.Engine.PutAway();
        Assert.Equal(GuideSheetState.Nothing, g.Engine.Current);
        g.Asked.Clear();
        g.H.Advance(600);
        Assert.Empty(g.Asked);
        // Shown again it opens at its start.
        g.Open(News with { Search = "two" });
        Assert.Equal([0], g.Offsets);
    }

    [Fact]
    public void AListWithoutChannelsReadsNothingAhead()
    {
        using var g = new Guide { Total = 0 }.Open();
        g.Idle();
        Assert.Single(g.Asked);
        Assert.Equal((0, false), (g.Sheet.Total, g.Engine.Current.IsPending));
    }

    [Fact]
    public void ALeftGuideReadsNothingAndComesBackAsItWas()
    {
        using var g = new Guide().At(16_000, 100, 119);
        g.Engine.Rest();
        g.H.Event("tv.guide_changed", "rev");
        g.H.Advance(1_200);
        Assert.Empty(g.Asked);
        Assert.Equal("ch-100", g.Row(100));
        var gate = Gate();
        g.Hold = _ => gate.Task;
        g.Engine.Resume();
        g.H.Pump();
        // The rows are read again, and stand meanwhile.
        Assert.Equal([100], g.Offsets);
        Assert.Equal("ch-100", g.Row(100));
    }

    [Fact]
    public void AnotherProfileEndsIt()
    {
        using var g = new Guide().Open();
        g.H.Client.SetProfile("profile-2");
        _ = g.H.Reads.LineupKey;
        g.Asked.Clear();
        g.SeeRows(5_000, 5_010);
        g.Engine.Show(Kids, Hour);
        g.H.Advance(400);
        Assert.Empty(g.Asked);
    }

    // ---- reading again -------------------------------------------------------------------------------------------

    [Fact]
    public async Task AScheduleChangeReadsWhatIsOnScreenAndTheRestWhenItIsNextShown()
    {
        using var g = new Guide().Open();
        g.SeeRows(8_000, 8_010);
        g.H.Advance(.2);
        g.SeeRows(0, 10);
        g.H.Advance(.2);
        g.Asked.Clear();
        var sheet = g.Sheet;
        var changes = g.Changes;
        g.H.Event("tv.guide_changed", "rev");
        await g.H.Rest();
        Assert.Equal([0], g.Offsets);
        // The same news leaves the same sheet.
        Assert.Same(sheet, g.Sheet);
        Assert.InRange(g.Changes - changes, 0, 2);
        g.SeeRows(8_000, 8_010);
        // The third move within half a second: it waits as for a held key.
        g.H.Advance(.3);
        Assert.Equal([0, 8_000], g.Offsets);
    }

    [Fact]
    public async Task OnlyTheRowThatChangedIsAnotherObject()
    {
        static string Program(string title) => $$"""
            {"start_at":"2026-01-02T17:00:00.000Z","end_at":"2026-01-02T23:00:00.000Z","status":"program","program":{"id":"p","channel_id":"c","title":"{{title}}","start_at":"2026-01-02T17:00:00.000Z","end_at":"2026-01-02T23:00:00.000Z","categories":[],"is_live":false,"is_new":false} }
            """;
        using var g = new Guide { Cells = _ => Program("One") }.Open();
        var before = g.Sheet.Blocks[0].Rows;
        g.Cells = row => Program(row == 7 ? "Two" : "One");
        g.H.Event("tv.guide_changed", "rev");
        await g.H.Rest();
        var after = g.Sheet.Blocks[0].Rows;
        Assert.Equal([7], Enumerable.Range(0, 50).Where(row => !ReferenceEquals(before[row], after[row])));
        Assert.Equal("Two", after[7].Cells[0].Program!.Title);
        Assert.Equal(before[7].Cells[0].Key, after[7].Cells[0].Key);
    }

    [Fact]
    public async Task AStarTurnsAtOnceInItsRowAlone()
    {
        using var g = new Guide().Open();
        var before = g.Sheet.Blocks[0].Rows;
        var write = g.H.Reads.SetFavoriteAsync("ch-3", true);
        g.H.Pump();
        Assert.True(g.Sheet.RowAt(3)!.Channel.Favorite);
        Assert.Same(before[3].Cells, g.Sheet.RowAt(3)!.Cells);
        Assert.Same(before[4], g.Sheet.RowAt(4));
        await write;
    }

    [Fact]
    public void WhatIsOnNowIsReadAgainWhenTheWindowComesBackAMinuteOn()
    {
        using var g = new Guide().Open();
        g.Idle();
        g.Asked.Clear();
        g.H.Reads.WindowShown = false;
        g.H.Advance(120);
        Assert.Empty(g.Asked);
        g.H.Reads.WindowShown = true;
        g.H.Advance(2);
        // The stretch after, read ahead, does not hold now.
        Assert.Equal([(First, 0)], g.Asked.Select(ask => (ask.Start, ask.Offset)));
        g.H.Reads.WindowShown = false;
        g.H.Advance(30);
        g.H.Reads.WindowShown = true;
        g.H.Advance(2);
        Assert.Single(g.Asked);
    }

    [Fact]
    public void AHiddenWindowReadsNothingAheadUntilItIsBack()
    {
        using var g = new Guide();
        g.H.Reads.WindowShown = false;
        g.Open();
        g.Idle();
        Assert.Single(g.Asked);
        g.H.Reads.WindowShown = true;
        g.Idle();
        Assert.Equal(4, g.Asked.Count);
    }

    [Fact]
    public void WhatIsOnNowIsReadEveryFiveMinutesWhileNoEventCanSayWhatChanged()
    {
        using var g = new Guide().Open();
        g.Idle();
        g.Asked.Clear();
        g.H.Advance(1_800);
        Assert.Empty(g.Asked);
        g.H.Reads.EventsLive = false;
        g.H.Advance(301);
        Assert.Equal((First, 0), (g.Asked[0].Start, g.Asked[0].Offset));
        g.Asked.Clear();
        g.H.Advance(601);
        Assert.Equal(2, g.Asked.Count(ask => ask is { Start: First, Offset: 0 }));
        g.H.Reads.EventsLive = true;
        g.H.Pump();
        g.Asked.Clear();
        g.H.Advance(1_800);
        Assert.Empty(g.Asked);
    }

    [Fact]
    public void ASearchIsReadAgainByTheClockSoonerWhileItIsPartial()
    {
        using var g = new Guide { Total = 0, Partial = true }.Open(News);
        Assert.True(g.Engine.Current.SearchPartial);
        (g.Partial, g.Total) = (false, 1);
        g.H.Advance(5);
        Assert.Equal((1, false, 2), (g.Sheet.Total, g.Engine.Current.SearchPartial, g.Asked.Count(ask => ask.Start == First)));
        g.H.Advance(1);
        // The title that matched ends while the same search stays open.
        g.Total = 0;
        g.H.Advance(58);
        Assert.Equal(1, g.Sheet.Total);
        g.H.Advance(1);
        Assert.Equal(0, g.Sheet.Total);
    }

    [Fact]
    public async Task ASearchWhoseOrderChangedStaysWholeUntilTheRowsOnScreenAreIn()
    {
        using var g = new Guide { Search = () => "s1" }.Open(News);
        g.H.Advance(30);
        g.SeeRows(40, 60);
        g.H.Advance(1);
        Assert.Equal(("ch-0", "ch-50"), (g.Row(0), g.Row(50)));
        g.Asked.Clear();
        // The first block's own refresh brings the news. The second is asked again at once.
        g.Search = () => "s2";
        var gate = Gate();
        g.Hold = ask => ask.Offset == 50 ? gate.Task : null;
        g.H.Advance(29.5);
        Assert.Equal([0, 50], g.Offsets.Take(2));
        Assert.Equal(("ch-0", "ch-50"), (g.Row(0), g.Row(50)));
        g.Hold = _ => null;
        gate.SetResult();
        await g.H.Until(() => !g.Engine.Current.IsFetching);
        Assert.Equal(("ch-0", "ch-50"), (g.Row(0), g.Row(50)));
    }

    [Fact]
    public void AnOrderThatChangesWithEveryAnswerIsNotChased()
    {
        var order = 0;
        using var g = new Guide { Search = () => "s" + order++ }.Open(News);
        g.H.Advance(.1);
        g.SeeRows(40, 60);
        g.H.Advance(20);
        // Each block's own read, and once more for the order that moved.
        Assert.Equal(4, g.Asked.Count(ask => ask.Start == First && ask.Offset <= 50));
        // What is read ahead brings yet another order, and takes no rows from the screen.
        Assert.True(g.Asked.Count > 4);
        Assert.True(g.Row(40) != null || g.Row(50) != null);
    }

    // ---- failures ------------------------------------------------------------------------------------------------

    [Fact]
    public void AFirstReadThatFailsIsThePagesAndIsReadAgainOnRequestOnly()
    {
        using var g = new Guide { Fails = _ => (403, "forbidden") }.Open();
        Assert.True(g.Engine.Current is { Error: not null, Sheet: null, IsPending: false });
        g.Fails = _ => null;
        g.H.Advance(600);
        Assert.Single(g.Asked);
        g.Engine.Retry();
        g.H.Pump();
        Assert.True(g.Engine.Current is { Error: null, Failed: [] });
        Assert.Equal("ch-0", g.Row(0));
    }

    [Fact]
    public void APartThatFailsIsSaidWhereItIsAndTheRestStays()
    {
        using var g = new Guide().Open();
        g.Fails = ask => ask.Start == Second ? (403, "forbidden") : null;
        g.See(T0 + 4 * Hour);
        g.H.Advance(1);
        Assert.Equal([new GuideFailedPart(0, 50, new(T0 + 5 * Hour, T0 + 11 * Hour))], g.Engine.Current.Failed);
        Assert.Equal((null, "ch-0"), (g.Engine.Current.Error, g.Row(0)));
        g.Fails = _ => null;
        g.Engine.Retry();
        g.H.Pump();
        Assert.Empty(g.Engine.Current.Failed);
        Assert.Equal(T0 + 11 * Hour, g.Sheet.Held.ToMs);
    }

    [Fact]
    public async Task ARefusedSearchIsNotAskedAgainByTheScheduleOrTheClock()
    {
        using var g = new Guide { Fails = ask => ask.IsSearch ? (422, "validation_failed") : null }.Open(News);
        g.H.Advance(300);
        g.H.Event("tv.guide_changed", "rev");
        await g.H.Rest();
        Assert.Single(g.Asked);
        Assert.True(Core.Api.TvProblems.IsSearchRefused(g.Engine.Current.Error));
    }

    [Fact]
    public void ChannelsTurnedOffAreSaidSo()
    {
        using var g = new Guide { Fails = _ => (409, "capability_disabled") }.Open();
        Assert.True(g.Engine.Current is { Disabled: true, Failed: [] });
    }

    // ---- a lineup that changes -----------------------------------------------------------------------------------

    [Fact]
    public void ItStaysOnTheViewersChannelWhenChannelsAreAddedAboveIt()
    {
        using var g = new Guide { Moves = true }.At(16_000, 90, 110);
        g.Added = 30;
        g.LineupMoves();
        Assert.Equal(["ch-90"], g.Placed);
        Assert.Equal(new GuideMove(1, 30, 120), g.Engine.Current.Moved);
        Assert.Equal(("ch-90", "rev-2", 120), (g.Row(120), g.Sheet.LineupRevision, g.Engine.FirstRow));
        // The rows around the channel's new place, and no walk to them.
        Assert.Equal([100], g.Offsets.Where(offset => offset is >= 100 and < 150).Distinct());
        // It goes on from the new place.
        g.Asked.Clear();
        g.SeeRows(120, 140);
        g.H.Advance(1);
        Assert.NotEmpty(g.Asked);
        Assert.DoesNotContain((First, 100), g.Asked.Select(ask => (ask.Start, ask.Offset)));
    }

    [Theory]
    // A hundred on top of a hundred: the channel is past the end the old list had.
    [InlineData(100, 80, 100, 180, 200)]
    // The first hundred go.
    [InlineData(200, 180, -100, 80, 100)]
    public void ItFollowsTheChannelToWhereverItIs(int total, int row, int added, int now, int length)
    {
        using var g = new Guide { Moves = true }.At(total, row, row + 19);
        g.Added = added;
        g.LineupMoves();
        Assert.Equal((now, length), (g.Engine.Current.Moved!.Value.FirstRow, g.Sheet.Total));
        Assert.Equal("ch-" + row, g.Row(now));
    }

    [Fact]
    public void ItStaysAtTheRowsWhenTheirChannelIsGone()
    {
        using var g = new Guide().At(200, 80, 99);
        g.Added = -90;
        g.LineupMoves();
        Assert.Null(g.Engine.Current.Moved);
        Assert.Equal(("ch-170", 110), (g.Row(80), g.Sheet.Total));
    }

    [Fact]
    public void AListThatEndsAboveTheViewShowsItsNewEnd()
    {
        using var g = new Guide().At(200, 180, 199);
        g.Cut = 150;
        g.LineupMoves();
        Assert.Equal((50, "rev-2", "ch-49"), (g.Sheet.Total, g.Sheet.LineupRevision, g.Row(49)));
    }

    [Fact]
    public async Task TheRowsBeforeStandWholeWhileTheChannelIsFoundAndNothingElseIsRead()
    {
        using var g = new Guide { Moves = true }.At(16_000, 100, 119);
        var found = Gate();
        g.PlaceGate = found.Task;
        g.Added = 30;
        g.LineupMoves();
        g.H.Advance(1);
        Assert.Empty(g.Asked);
        Assert.Equal(("rev", "ch-100"), (g.Sheet.LineupRevision, g.Row(100)));
        // Found; its rows are not in yet. The old ones are still told by their old places.
        var rows = Gate();
        g.Hold = _ => rows.Task;
        found.SetResult();
        await g.H.Until(() => g.Asked.Count > 0);
        Assert.Equal(("rev", "ch-100", null), (g.Sheet.LineupRevision, g.Row(100), g.Engine.Current.Moved));
        g.Hold = _ => null;
        rows.SetResult();
        await g.H.Until(() => g.Engine.Current.Moved != null);
        Assert.Equal(("rev-2", "ch-100"), (g.Sheet.LineupRevision, g.Row(130)));
    }

    [Fact]
    public async Task ANewLineupThatFailsIsSaidOverTheOldRowsAndReadOnRequest()
    {
        using var g = new Guide { Moves = true }.At(16_000, 100, 119);
        g.Added = 50;
        g.Fails = _ => (403, "forbidden");
        g.LineupMoves();
        // Row 150 is row 100 of what is drawn.
        Assert.Equal((100, 150), g.Engine.Current.Failed.Select(part => (part.FromRow, part.EndRow)).Single());
        Assert.Equal(("rev", null), (g.Sheet.LineupRevision, g.Engine.Current.Moved));
        g.Fails = _ => null;
        g.Engine.Retry();
        await g.H.Until(() => g.Engine.Current.Moved != null);
        Assert.Equal("ch-100", g.Row(150));
        Assert.Empty(g.Engine.Current.Failed);
    }

    [Fact]
    public async Task AnotherListIsNotLookedThroughForTheChannelOfTheLast()
    {
        using var g = new Guide().At(16_000, 100, 119);
        var found = Gate();
        g.PlaceGate = found.Task;
        g.Added = 30;
        g.LineupMoves();
        g.Open(Kids);
        found.SetResult();
        await g.H.Rest();
        g.Idle();
        Assert.Single(g.Placed);
        Assert.Equal(("kid-0", null), (g.Row(0), g.Engine.Current.Moved));
    }

    [Fact]
    public void ALineupChangeInAHiddenWindowIsOwedAndPaidOnce()
    {
        using var g = new Guide { Moves = true }.At(16_000, 100, 119);
        g.H.Reads.WindowShown = false;
        g.Added = 30;
        g.LineupMoves();
        g.H.Advance(10);
        Assert.Empty(g.Asked);
        Assert.Empty(g.Placed);
        Assert.Equal("rev", g.Sheet.LineupRevision);
        g.H.Reads.WindowShown = true;
        g.H.Pump();
        Assert.Equal(("ch-100", 1), (g.Row(130), g.Placed.Count));
    }

    [Fact]
    public async Task TwoLineupsNeverStandSideBySide()
    {
        // The server moved on; the block below answers first, for the new lineup, and the first one late.
        using var g = new Guide().Open();
        var late = Gate();
        g.H.Revision = "rev-2";
        g.Hold = ask => ask.Offset == 0 ? late.Task : null;
        g.SeeRows(45, 65);
        g.H.Advance(1);
        Assert.Equal(("rev", "ch-0", null), (g.Sheet.LineupRevision, g.Row(0), g.Row(50)));
        g.Hold = _ => null;
        late.SetResult();
        await g.H.Until(() => g.Sheet.LineupRevision == "rev-2");
        Assert.Equal(("ch-0", "ch-50"), (g.Row(0), g.Row(50)));
        // Each block of the stretch on screen was read once under the new lineup.
        Assert.Equal([0, 50], g.Asked.Where(ask => ask is { Revision: "rev-2", Start: First, Offset: <= 50 }).Select(ask => ask.Offset).Order());
    }

    [Fact]
    public async Task AnAnswerOfAnOlderLineupIsReadAgainAndNotDrawn()
    {
        // Rows 0 to 49 come from a server on rev-2 already; those below, first, from one still on rev, slowly.
        using var g = new Guide();
        var slow = Gate();
        g.H.Revision = "rev-2";
        var firstBelow = true;
        g.RevisionFor = ask => ask.Offset == 50 && firstBelow && !(firstBelow = false) ? "rev" : null;
        g.Hold = ask => ask.Revision == "rev" ? slow.Task : null;
        g.Open(row: 49);
        slow.SetResult();
        await g.H.Until(() => g.Row(50) != null && g.Row(0) != null);
        Assert.Equal("rev-2", g.Sheet.LineupRevision);
    }

    [Fact]
    public async Task AChannelsPlaceIsOneSmallReadAndAChannelNotThereHasNone()
    {
        using var g = new Guide();
        Assert.Equal(new TvRowPlace(8_000, 16_000), await g.H.Reads.PlaceOf(News, "ch-8000").GetAsync());
        Assert.Equal(("1", "news", "ch-8000"), (g.H.Requests[^1].Query["limit"], g.H.Requests[^1].Query["q"], g.H.Requests[^1].Query["around"]));
        Assert.Equal(new TvRowPlace(null, null), await g.H.Reads.PlaceOf(TvListFilter.Everything, "ch-99999").GetAsync());
        await g.H.Reads.PlaceOf(News, "ch-8000").GetAsync();
        Assert.Equal(2, g.Placed.Count);
    }
}

/// <summary>Requests in their turn (WebUI <c>requestLimiter.test.ts</c>).</summary>
public sealed class RequestLimiterTests
{
    [Fact]
    public async Task TheMostUrgentGoesFirstAndOneCancelledWhileItWaitsIsNotMade()
    {
        var limiter = new RequestLimiter(1);
        var made = new List<string>();
        var gates = new Dictionary<string, TaskCompletionSource<int>>();
        Task<int> Run(string name, Func<int> priority, CancellationToken ct = default)
        {
            gates[name] = new();
            return limiter.RunAsync(() => { made.Add(name); return gates[name].Task; }, priority, ct);
        }
        var urgent = false;
        using var left = new CancellationTokenSource();
        var first = Run("first", () => 0);
        var ahead = Run("ahead", () => 1);
        var gone = Run("gone", () => 0, left.Token);
        var raised = Run("raised", () => urgent ? 0 : 1);
        Assert.Equal((1, 3), limiter.Load);
        left.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => gone);
        urgent = true;
        gates["first"].SetException(new InvalidOperationException());
        await Assert.ThrowsAsync<InvalidOperationException>(() => first);
        Assert.Equal(["first", "raised"], made);
        gates["raised"].SetResult(2);
        gates["ahead"].SetResult(3);
        Assert.Equal((2, 3), (await raised, await ahead));
        Assert.Equal((0, 0), limiter.Load);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Run("late", () => 0, left.Token));
        Assert.DoesNotContain("late", made);
    }
}
