using SiloPlayer.Core.Models.Tv;
using SiloPlayer.Core.Services.Tv;

namespace SiloPlayer.Tests.LiveGuide;

/// <summary>Guide pages for tests. Times are minutes from <see cref="Start"/>.</summary>
internal static class GuideMade
{
    public static readonly DateTimeOffset Start = new(2026, 1, 2, 18, 0, 0, TimeSpan.Zero);
    public static readonly GuideSpan Window = new(Ms(0), Ms(360));

    public static DateTimeOffset At(double minutes) => Start.AddMinutes(minutes);
    public static long Ms(double minutes) => At(minutes).ToUnixTimeMilliseconds();

    /// <summary>A program, with its cell cut to where it is asked for.</summary>
    public static TvGuideCell Program(string id, double from, double to, double? cutFrom = null, double? cutTo = null, string? listing = null) => new()
    {
        StartAt = At(Math.Max(from, cutFrom ?? from)),
        EndAt = At(Math.Min(to, cutTo ?? to)),
        Status = "program",
        Program = new() { Id = id, Title = "Title " + id, StartAt = At(from), EndAt = At(to), Listing = listing },
    };

    public static TvGuideCell Block(double from, double to, int count = 12, double? cutFrom = null, double? cutTo = null) => new()
    {
        StartAt = At(Math.Max(from, cutFrom ?? from)),
        EndAt = At(Math.Min(to, cutTo ?? to)),
        Status = "block",
        Block = new() { StartAt = At(from), EndAt = At(to), ProgramCount = count },
    };

    public static TvGuideCell Gap(double from, double to) => new() { StartAt = At(from), EndAt = At(to), Status = "unavailable", Reason = "no_program" };

    /// <summary>What a channel shows over a window of its timeline, as the server answers it: cut to the window, and tiled.</summary>
    public static TvGuideRow Row(string id, double from, double to, params TvGuideCell[] timeline)
    {
        var cells = new TvList<TvGuideCell>();
        var at = At(from);
        foreach (var whole in timeline)
        {
            if (whole.EndAt <= At(from) || whole.StartAt >= At(to)) continue;
            var cell = whole with { StartAt = whole.StartAt < At(from) ? At(from) : whole.StartAt, EndAt = whole.EndAt > At(to) ? At(to) : whole.EndAt };
            if (cell.StartAt > at) cells.Add(new() { StartAt = at, EndAt = cell.StartAt, Status = "unavailable", Reason = "no_program" });
            cells.Add(cell);
            at = cell.EndAt;
        }
        if (at < At(to)) cells.Add(new() { StartAt = at, EndAt = At(to), Status = "unavailable", Reason = "no_program" });
        return new() { Channel = Channel(id), Cells = cells };
    }

    public static TvChannel Channel(string id) => new() { Id = id, Name = "Channel " + id, Mode = "scheduled" };

    /// <summary>The cells of a row: "program 0-60".</summary>
    public static string Cells(GuideRow row)
        => string.Join(' ', row.Cells.Select(cell => $"{cell.Kind.ToString().ToLowerInvariant()}:{(cell.StartMs - Ms(0)) / 60_000}-{(cell.EndMs - Ms(0)) / 60_000}"));

    public static void AssertTiled(IReadOnlyList<GuideRow> rows, long from, long to)
    {
        foreach (var row in rows)
        {
            Assert.Equal((from, to), (row.Cells[0].StartMs, row.Cells[^1].EndMs));
            for (var at = 1; at < row.Cells.Count; at++) Assert.Equal(row.Cells[at - 1].EndMs, row.Cells[at].StartMs);
            Assert.Equal(row.Cells.Count, row.Cells.Select(cell => cell.Key).Distinct().Count());
        }
    }
}

/// <summary>One block of the guide (WebUI <c>guideBlocks.test.ts</c>, <c>guide.test.ts</c>): the pages and passes it takes, and that its rows tile it.</summary>
public sealed class GuideBlockReaderTests
{
    private sealed record Ask(double From, int Limit, int Offset, string? Cursor);

    private readonly List<Ask> _asked = [];

    /// <summary>Reads a block; <paramref name="answer"/> gets where the page starts in minutes, its offset and its cursor.</summary>
    private async Task<GuideBlock> Read(Func<Ask, TvGuidePage> answer, int number = 0, Action<DateTimeOffset>? answered = null)
        => await GuideBlockReader.ReadAsync((start, end, limit, at, _) =>
        {
            Assert.Equal(GuideMade.At(360), end);
            var query = new List<string>();
            at.AddTo(query);
            var place = query.SingleOrDefault()?.Split('=');
            var ask = new Ask((start - GuideMade.Start).TotalMinutes, limit, place?[0] == "offset" ? int.Parse(place[1]) : 0, place?[0] == "cursor" ? place[1] : null);
            _asked.Add(ask);
            var page = answer(ask);
            return Task.FromResult(page with { End = page.End == default ? end : page.End, LineupRevision = page.LineupRevision ?? "rev" });
        }, "list", number, GuideMade.Window, answered, default);

    /// <summary>A lineup of <paramref name="total"/> channels; a page holds at most <paramref name="cut"/> of them.</summary>
    private static Func<Ask, TvGuidePage> Lineup(int total, int cut = 1000) => ask =>
    {
        var from = ask.Cursor != null ? int.Parse(ask.Cursor) : ask.Offset;
        var to = Math.Min(total, from + Math.Min(ask.Limit, cut));
        return new()
        {
            Items = new(Enumerable.Range(from, Math.Max(0, to - from)).Select(at => GuideMade.Row("ch-" + at, 0, 360))),
            Page = new() { HasMore = to < total, NextCursor = to < total ? to.ToString() : null },
            Position = new() { Offset = from, Total = total },
        };
    };

    [Fact]
    public async Task OpensABlockAtItsPlaceAndGoesOnOnlyForItsOwnMissingRows()
    {
        var far = await Read(Lineup(16_000), 160);
        Assert.Equal([new Ask(0, 50, 8_000, null)], _asked);
        Assert.Equal((8_000, 16_000, 50, "ch-8000"), (far.Offset, far.Total, far.Rows.Count, far.Rows[0].Channel.Id));

        _asked.Clear();
        var cut = await Read(Lineup(16_000, 20), 2);
        Assert.Equal([new Ask(0, 50, 100, null), new Ask(0, 30, 0, "120"), new Ask(0, 10, 0, "140")], _asked);
        Assert.Equal("ch-149", cut.Rows[^1].Channel.Id);

        var last = await Read(Lineup(120), 2);
        Assert.Equal((20, 120), (last.Rows.Count, last.Total));
        Assert.Empty((await Read(Lineup(0))).Rows);
    }

    [Fact]
    public async Task ReadsTheRestOfAWindowCutShortAndLeavesNeitherAHoleNorAnOverlap()
    {
        var measured = new List<DateTimeOffset>();
        // Two dense channels, each cut at its own time. One program on each runs across both cuts.
        var block = await Read(ask => ask switch
        {
            { From: 0, Cursor: null } => new() { ServerTime = GuideMade.At(10), End = GuideMade.At(180), Items = [GuideMade.Row("a", 0, 180, GuideMade.Program("long", -30, 240))], Page = new() { HasMore = true, NextCursor = "b" } },
            { From: 0 } => new() { ServerTime = GuideMade.At(11), End = GuideMade.At(120), Items = [GuideMade.Row("b", 0, 120, GuideMade.Program("one", 0, 120))] },
            _ => new() { Items = [GuideMade.Row("a", 120, 360, GuideMade.Program("long", -30, 240), GuideMade.Program("next", 240, 360)), GuideMade.Row("b", 120, 360, GuideMade.Program("two", 120, 360)), GuideMade.Row("new", 120, 360)] },
        }, answered: measured.Add);
        Assert.Equal([new Ask(0, 50, 0, null), new Ask(0, 49, 0, "b"), new Ask(120, 2, 0, null)], _asked);
        Assert.Equal(["program:0-240 program:240-360", "program:0-120 program:120-360"], block.Rows.Select(GuideMade.Cells));
        Assert.Equal([GuideMade.At(10)], measured);
    }

    [Fact]
    public async Task ARepeatedIdAcrossAPartialResponseKeepsBothAirings()
    {
        var block = await Read(ask => ask.From == 0
            ? new() { End = GuideMade.At(120), Items = [GuideMade.Row("a", 0, 120, GuideMade.Program("film", 0, 120))] }
            : new() { Items = [GuideMade.Row("a", 120, 360, GuideMade.Program("film", 120, 360))] });
        Assert.Equal("program:0-120 program:120-360", GuideMade.Cells(block.Rows[0]));
        Assert.Equal(GuideMade.At(120), block.Rows[0].Cells[1].Program!.StartAt);
    }

    [Fact]
    public async Task ADifferentCellThatOverlapsStartsWhereTheRowEnds()
    {
        var block = await Read(ask => ask switch
        {
            { From: 0, Cursor: null } => new() { End = GuideMade.At(180), Items = [GuideMade.Row("a", 0, 180, GuideMade.Program("p", 0, 180))], Page = new() { HasMore = true, NextCursor = "b" } },
            { From: 0 } => new() { End = GuideMade.At(120), Items = [GuideMade.Row("b", 0, 120, GuideMade.Program("q", 0, 120))] },
            _ => new() { Items = [GuideMade.Row("a", 120, 360), GuideMade.Row("b", 120, 360)] },
        });
        Assert.Equal("program:0-180 unavailable:180-360", GuideMade.Cells(block.Rows[0]));
        GuideMade.AssertTiled(block.Rows, GuideMade.Ms(0), GuideMade.Ms(360));
    }

    [Fact]
    public async Task BlocksOfShortProgramsAreJoinedByTheirOwnStart()
    {
        // The first answer ends inside one run; the next brings the rest of it and another.
        var block = await Read(ask => ask.From == 0
            ? new() { End = GuideMade.At(15), Items = [GuideMade.Row("a", 0, 15, GuideMade.Block(0, 30))] }
            : new() { Items = [GuideMade.Row("a", 15, 360, GuideMade.Block(0, 30), GuideMade.Block(30, 60, 9), GuideMade.Program("p", 60, 360))] });
        Assert.Equal("block:0-30 block:30-60 program:60-360", GuideMade.Cells(block.Rows[0]));
        Assert.Equal([12, 9], block.Rows[0].Cells.Take(2).Select(cell => cell.Cell.Block!.ProgramCount));
        Assert.Equal(GuideMade.At(30), block.Rows[0].Cells[0].Cell.EndAt);
        GuideMade.AssertTiled(block.Rows, GuideMade.Ms(0), GuideMade.Ms(360));
    }

    [Fact]
    public async Task ABlockReadWhileTheLineupChangesIsReadAgainAndNotMadeOfTwo()
    {
        await Assert.ThrowsAsync<TvLineupMovedException>(() => Read(ask => ask.From == 0
            ? new() { LineupRevision = "rev-1", End = GuideMade.At(120), Items = [GuideMade.Row("a", 0, 120)] }
            : new() { LineupRevision = "rev-2", Items = [GuideMade.Row("a", 120, 360)] }));
        await Assert.ThrowsAsync<TvLineupMovedException>(() => Read(ask => ask.Cursor == null
            ? new() { SearchRevision = "s1", Items = [GuideMade.Row("a", 0, 360)], Page = new() { HasMore = true, NextCursor = "b" } }
            : new() { SearchRevision = "s2", Items = [GuideMade.Row("b", 0, 360)] }));
    }

    [Fact]
    public async Task TimeTheServerNeverGivesIsNothingScheduled()
    {
        // It answers less than the window and never says more; and one that never moves on is given up.
        var block = await Read(_ => new() { Items = [new() { Channel = GuideMade.Channel("a"), Cells = [GuideMade.Program("p", 0, 120)] }] });
        Assert.Equal("program:0-120 unavailable:120-360", GuideMade.Cells(block.Rows[0]));
        _asked.Clear();
        await Read(ask => new() { End = GuideMade.At(ask.From + 1), Items = [GuideMade.Row("a", ask.From, ask.From + 1)] });
        Assert.Equal(12, _asked.Count);
    }

    [Fact]
    public async Task ACellCarriesWhatTheCatalogSaysOfItsProgram()
    {
        var cell = GuideMade.Program("p", 0, 360);
        cell = cell with { Program = cell.Program! with { MediaItemId = "movie:1" } };
        var block = await Read(_ => new() { Items = [GuideMade.Row("a", 0, 360, cell)], Summaries = new() { ["movie:1"] = new() { MediaItemId = "movie:1", Year = 2024 }, ["movie:2"] = new() } });
        Assert.Equal(2024, block.Rows[0].Cells[0].Summary!.Year);
    }

    [Fact]
    public void ACellIsNamedByWhatItHoldsWhereverItIsCut()
    {
        static string Key(TvGuideCell cell) => GuideCell.Of("a", cell).Key;
        Assert.Equal(Key(GuideMade.Program("film", -60, 180)), Key(GuideMade.Program("film", -60, 180, cutFrom: 30)));
        Assert.NotEqual(Key(GuideMade.Program("film", 0, 60)), Key(GuideMade.Program("film", 60, 120)));
        Assert.Equal(Key(GuideMade.Block(-15, 30)), Key(GuideMade.Block(-15, 30, cutFrom: 0)));
        var night = GuideMade.Program("night", 0, 2400, listing: "none");
        Assert.Equal(GuideCellKind.Unlisted, GuideCell.KindOf(night));
        Assert.Equal(Key(night), Key(night with { StartAt = GuideMade.At(1800) }));
        // A status this build does not know, and a block without its body, are drawn as nothing.
        Assert.Equal(GuideCellKind.Unavailable, GuideCell.KindOf(GuideMade.Block(0, 30) with { Status = "intermission" }));
        Assert.Equal(GuideCellKind.Unavailable, GuideCell.KindOf(GuideMade.Block(0, 30) with { Block = null }));
    }
}

/// <summary>Stretches as one timeline (WebUI <c>joinGuideWindows</c>), and what stays the same object.</summary>
public sealed class GuideJoinTests
{
    /// <summary>A block over six hours from <paramref name="hour"/>, of whole timelines by channel.</summary>
    private static GuideBlock Block(int hour, params (string Id, TvGuideCell[] Cells)[] timelines) => new()
    {
        ListKey = "list", Number = 0, Offset = 0, Total = timelines.Length, StartMs = GuideMade.Ms(hour * 60), EndMs = GuideMade.Ms(hour * 60 + 360),
        Rows = timelines.Select(line => GuideMade.Row(line.Id, hour * 60, hour * 60 + 360, line.Cells))
            .Select(row => new GuideRow(row.Channel, row.Cells.Select(cell => GuideCell.Of(row.Channel.Id, cell)).ToArray())).ToArray(),
    };

    private static SheetBlock Join(SheetBlock? before, GuideBlock lead, params GuideBlock[] parts)
        => GuideJoin.Stretches(parts, lead, id => before?.Rows.FirstOrDefault(row => row.Channel.Id == id));

    [Fact]
    public void RepeatedIdsAtTheStretchBoundaryAreSeparateAirings()
    {
        foreach (var listing in new string?[] { null, "none" })
        {
            var first = Block(0, ("a", [GuideMade.Program("film", 0, 360, listing: listing)]));
            var next = Block(6, ("a", [GuideMade.Program("film", 360, 720, listing: listing)]));
            var row = Join(null, first, first, next).Rows[0];
            Assert.Equal(2, row.Cells.Count);
            Assert.Equal(next.Rows[0].Cells[0].Key, row.CellAt(GuideMade.Ms(360))!.Key);
        }
    }

    [Fact]
    public void WhatCrossesFromOneStretchIntoTheNextIsOneCell()
    {
        (string, TvGuideCell[])[] lines =
        [
            ("program", [GuideMade.Program("early", 0, 300), GuideMade.Program("across", 300, 480), GuideMade.Program("late", 480, 720)]),
            ("spill", [GuideMade.Block(330, 363, 14), GuideMade.Block(363, 390, 9)]),
            ("meet", [GuideMade.Block(330, 360), GuideMade.Block(360, 390)]),
            ("empty", []),
        ];
        var (first, second) = (Block(0, lines), Block(6, lines));
        var joined = Join(null, first, first, second);
        Assert.Equal(["program:0-300 program:300-480 program:480-720", "unavailable:0-330 block:330-363 block:363-390 unavailable:390-720",
            "unavailable:0-330 block:330-360 block:360-390 unavailable:390-720", "unavailable:0-720"], joined.Rows.Select(GuideMade.Cells));
        GuideMade.AssertTiled(joined.Rows, GuideMade.Ms(0), GuideMade.Ms(720));
        // What lies inside one stretch is the cell as it was read.
        Assert.Same(first.Rows[0].Cells[0], joined.Rows[0].Cells[0]);
    }

    [Fact]
    public void EmptyTimeKeepsItsKeyWhenAStretchIsAddedBeforeItOrDropped()
    {
        (string, TvGuideCell[])[] lines = [("empty", []), ("one", [GuideMade.Program("only", 420, 480)])];
        var (before, first, second) = (Block(-6, lines), Block(0, lines), Block(6, lines));
        var drawn = Join(null, first, first, second);
        var keys = drawn.Rows.SelectMany(row => row.Cells).Select(cell => cell.Key).ToList();

        var grown = Join(drawn, first, before, first, second);
        Assert.Equal(GuideMade.Ms(-360), grown.Rows[0].Cells[0].StartMs);
        Assert.Equal(keys, grown.Rows.SelectMany(row => row.Cells).Select(cell => cell.Key));
        var shrunk = Join(grown, second, second);
        Assert.Equal("unavailable:360-720", GuideMade.Cells(shrunk.Rows[0]));
        Assert.Equal(keys, shrunk.Rows.SelectMany(row => row.Cells).Select(cell => cell.Key));
        GuideMade.AssertTiled(shrunk.Rows, GuideMade.Ms(360), GuideMade.Ms(720));
    }

    [Fact]
    public void TheRowsAreThoseOfTheStretchTheViewIsAt()
    {
        // The lineup lost b between the two reads, and c came.
        var (stale, fresh) = (Block(0, ("a", []), ("b", [])), Block(6, ("a", []), ("c", [])));
        var joined = Join(null, fresh, stale, fresh);
        Assert.Equal(["a", "c"], joined.Rows.Select(row => row.Channel.Id));
        GuideMade.AssertTiled(joined.Rows, GuideMade.Ms(0), GuideMade.Ms(720));
        Assert.Equal(["a", "b"], Join(null, stale, stale, fresh).Rows.Select(row => row.Channel.Id));
    }

    [Fact]
    public void WhatBringsNoNewsStaysTheSameObject()
    {
        TvGuideCell[] cells = [GuideMade.Program("p", 0, 60), GuideMade.Program("q", 60, 360)];
        var held = Block(0, ("a", cells), ("b", cells));
        Assert.Same(held, GuideBlock.Merge(held, Block(0, ("a", cells), ("b", cells))));

        TvGuideCell[] changed = [cells[0], GuideMade.Program("other", 60, 360)];
        var next = GuideBlock.Merge(held, Block(0, ("a", cells), ("b", changed)));
        Assert.Same(held.Rows[0], next.Rows[0]);
        Assert.NotSame(held.Rows[1], next.Rows[1]);
        Assert.Same(held.Rows[1].Cells[0], next.Rows[1].Cells[0]);

        // A star turned is another row of the same cells.
        var starred = held.WithFavorite("b", true);
        Assert.Same(held.Rows[0], starred.Rows[0]);
        Assert.Same(held.Rows[1].Cells, starred.Rows[1].Cells);
        Assert.Same(held, held.WithFavorite("gone", true));
        Assert.Same(starred, starred.WithFavorite("b", true));

        // A stretch added keeps the cells it does not reach.
        var drawn = Join(null, held, held);
        var grown = Join(drawn, held, held, Block(6, ("a", []), ("b", [])));
        Assert.Same(held.Rows[0].Cells[0], grown.Rows[0].Cells[0]);
        Assert.Same(grown.Rows[0], Join(grown, held, held, Block(6, ("a", []), ("b", []))).Rows[0]);
    }

    [Fact]
    public void APictureSignedAgainDrawsTheSame()
    {
        static GuideCell Cell(string signature, string title = "T") => new("k", 0, 1, new()
        {
            Status = "program", Program = new() { Id = "p", Title = title, ImageUrl = "/api/v2/tv/program-images/1?" + signature },
        }, new() { Year = 2024, BackdropUrl = "/a/b.webp?" + signature, PosterUrl = "/a/p.webp?" + signature });
        Assert.NotEqual(Cell("exp=1"), Cell("exp=2"));
        Assert.True(Cell("exp=1").DrawsAs(Cell("exp=2")));
        Assert.False(Cell("exp=1").DrawsAs(Cell("exp=1", "Other")));
        var channel = GuideMade.Channel("a") with { LogoUrl = "/api/v2/tv/channel-logos/x?exp=1" };
        Assert.True(GuideRow.DrawsAs(channel, channel with { LogoUrl = "/api/v2/tv/channel-logos/x?exp=2" }));
        Assert.False(GuideRow.DrawsAs(channel, channel with { Favorite = true }));
    }

    [Fact]
    public void ARowFindsItsCellsByTime()
    {
        var row = Block(0, ("a", [GuideMade.Program("p", 0, 60), GuideMade.Program("q", 60, 90)])).Rows[0];
        Assert.Equal([0, 0, 1, 2, 2], new[] { GuideMade.Ms(-5), GuideMade.Ms(59), GuideMade.Ms(60), GuideMade.Ms(90), GuideMade.Ms(900) }.Select(row.IndexAt));
        Assert.Equal((0, 2), row.Within(new(GuideMade.Ms(30), GuideMade.Ms(90))));
        Assert.Equal((1, 3), row.Within(new(GuideMade.Ms(60), GuideMade.Ms(91))));
        Assert.Equal((-1, null), (new GuideRow(row.Channel, []).IndexAt(0), new GuideRow(row.Channel, []).CellAt(0)));
    }

    [Fact]
    public void ASheetFindsRowsByPlaceAndByChannelInBlocksFarApart()
    {
        static SheetBlock At(int offset, int count, long from = 0)
            => new(offset, Enumerable.Range(offset, count).Select(at => new GuideRow(GuideMade.Channel("ch-" + at), [])).ToArray(), from, from + 1, "rev");
        var sheet = new GuideSheet(200_000, [At(0, 50), At(8_000, 50, 5)], "rev", default);
        Assert.Equal("ch-8010", sheet.RowAt(8_010)!.Channel.Id);
        Assert.Null(sheet.RowAt(60));
        Assert.Null(sheet.RowAt(-1));
        Assert.Equal((8_049, null, 5L), (sheet.IndexOf("ch-8049"), sheet.IndexOf("ch-60"), sheet.BlockAt(8_001)!.StartMs));
        Assert.False(sheet.IsWhole);
        // A block longer than usual.
        var whole = new GuideSheet(120, [At(0, 120)], "rev", default);
        Assert.Equal(("ch-119", 75, true), (whole.RowAt(119)!.Channel.Id, whole.IndexOf("ch-75"), whole.IsWhole));
    }
}
