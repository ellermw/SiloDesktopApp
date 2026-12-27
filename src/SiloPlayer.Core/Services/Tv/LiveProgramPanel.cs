using SiloPlayer.Core.Models.Tv;

namespace SiloPlayer.Core.Services.Tv;

/// <summary>What follows on the channel after what a details panel shows: a program, or a block of short ones.</summary>
public sealed record LiveUpNext(string Key, DateTimeOffset StartAt, TvProgram? Program, TvProgramSummary? Summary, int BlockCount = 0)
{
    public string Heading => Program != null ? LiveProgramText.Heading(Program, Summary) : LiveProgramPanel.BlockHeading(BlockCount);
}

/// <summary>What a details panel shows (WebUI <c>panelData.ts</c>): a stretch of one channel's time, and what is on in it.</summary>
public sealed record LiveProgramPanel
{
    public const int UpNextShown = 3;

    public required TvChannel Channel { get; init; }
    /// <summary>The program in that time; null when nothing is scheduled, and for a block.</summary>
    public TvProgram? Program { get; init; }
    public TvProgramSummary? Summary { get; init; }
    /// <summary>How many programs the time holds when it is a block: a run of short programs shown as one entry.</summary>
    public int? BlockCount { get; init; }
    /// <summary>What is playing inside a block that is on air, once the page has asked.</summary>
    public TvOnNowProgram? Playing { get; init; }
    /// <summary>A live channel's time that no guide listing covers.</summary>
    public bool Unlisted { get; init; }
    public DateTimeOffset StartAt { get; init; }
    public DateTimeOffset EndAt { get; init; }
    /// <summary>The channel was showing this when the panel was made. See <see cref="IsOnNow"/>.</summary>
    public bool OnNow { get; init; }
    public IReadOnlyList<LiveUpNext> UpNext { get; init; } = [];

    /// <summary>A program, or a block of them, is in this time.</summary>
    public bool Scheduled => Program != null || BlockCount != null;

    /// <summary>On air while it runs: one that ended while the next read is on its way is not shown as live with a minute left.</summary>
    public bool IsOnNow(DateTimeOffset now) => OnNow && Scheduled && StartAt <= now && now < EndAt;

    public string Heading => Program != null ? LiveProgramText.Heading(Program, Summary)
        : BlockCount is { } count ? BlockHeading(count)
        : Unlisted ? LiveStrings.Get("tv.guide.noListings", "No listings")
        : LiveStrings.Get("web.tv.cell.unavailable", "Nothing scheduled");

    public static string BlockHeading(int count)
        => LiveStrings.Get("web.tv.block.count", count == 1 ? "1 short program" : LiveStrings.Count(count) + " short programs", ("count", count));

    /// <summary>The panel for what a channel shows now, from its On Now item. Null when nothing is on.</summary>
    public static LiveProgramPanel? Of(TvOnNowItem item) => item.Now is not { } now ? null : new()
    {
        Channel = item.Channel,
        Program = now.Program,
        Summary = now.Summary,
        StartAt = now.Program.StartAt,
        EndAt = now.Program.EndAt,
        OnNow = true,
        UpNext = item.Following.Take(UpNextShown).Select(next => new LiveUpNext(next.Program.Id, next.Program.StartAt, next.Program, next.Summary)).ToList(),
    };

    /// <summary>
    /// The panel for a guide cell, with what follows it on its row as far as that is held. A program and a block have their own
    /// times, which a cell cut by what is held does not share.
    /// </summary>
    public static LiveProgramPanel Of(GuideRow row, GuideCell cell, DateTimeOffset now)
    {
        var program = cell.Program;
        var block = cell.Kind == GuideCellKind.Block ? cell.Cell.Block : null;
        var unlisted = cell.Kind == GuideCellKind.Unlisted;
        var next = new List<LiveUpNext>();
        if (!unlisted)
            for (var at = Math.Max(0, row.IndexAt(cell.EndMs)); at < row.Cells.Count && next.Count < UpNextShown; at++)
            {
                var follows = row.Cells[at];
                if (follows.StartMs < cell.EndMs) continue;
                var start = DateTimeOffset.FromUnixTimeMilliseconds(follows.StartMs);
                if (follows.Program is { } later) next.Add(new(follows.Key, start, later, follows.Summary));
                else if (follows.Kind == GuideCellKind.Block) next.Add(new(follows.Key, start, null, null, follows.Cell.Block!.ProgramCount));
            }
        return new()
        {
            Channel = row.Channel,
            Program = program,
            Summary = program != null ? cell.Summary : null,
            BlockCount = block?.ProgramCount,
            Unlisted = unlisted,
            StartAt = program?.StartAt ?? block?.StartAt ?? DateTimeOffset.FromUnixTimeMilliseconds(cell.StartMs),
            EndAt = program?.EndAt ?? block?.EndAt ?? DateTimeOffset.FromUnixTimeMilliseconds(cell.EndMs),
            OnNow = cell.Contains(now.ToUnixTimeMilliseconds()),
            UpNext = next,
        };
    }

    /// <summary>
    /// What a channel's own read says is playing, when it belongs to the block in a cell: a program that starts inside the
    /// block while the block is on air. The read follows its own clock to the second, and in the moments after a block ends it
    /// already names what comes after.
    /// </summary>
    public static TvOnNowProgram? PlayingIn(GuideCell cell, TvOnNowProgram? playing, DateTimeOffset now)
        => cell is { Kind: GuideCellKind.Block, Cell.Block: { } block } && playing != null && block.StartAt <= now && now < block.EndAt
            && playing.Program.StartAt >= block.StartAt && playing.Program.StartAt < block.EndAt ? playing : null;

    /// <summary>
    /// When each thing that follows starts: to the minute, or to the second where two of them start inside one minute (short
    /// clips), so no time is said twice.
    /// </summary>
    public IReadOnlyList<string> UpNextTimes(LiveTimeText time)
    {
        var minutes = UpNext.Select(next => time.Time(next.StartAt)).ToList();
        return minutes.Distinct(StringComparer.Ordinal).Count() == minutes.Count ? minutes
            : UpNext.Select(next => time.Time(next.StartAt, seconds: true)).ToList();
    }

    /// <summary>The program's short facts, in the order the panel draws them (WebUI <c>ProgramChips</c>).</summary>
    public IReadOnlyList<LiveFact> Facts(DateTimeOffset now)
    {
        if (Program is not { } program) return [];
        var facts = new List<LiveFact>();
        void Add(LiveFactKind kind, string? text) { if (!string.IsNullOrWhiteSpace(text)) facts.Add(new(kind, text.Trim())); }

        var kindName = LiveProgramText.KnownKind(program.Kind) is { } known ? LiveStrings.Kind(known) : null;
        Add(LiveFactKind.Kind, kindName);
        Add(LiveFactKind.Rating, string.IsNullOrEmpty(Summary?.ContentRating) ? program.Rating : Summary.ContentRating);
        Add(LiveFactKind.Length, Summary?.Runtime is > 0 and { } runtime ? LiveProgramText.Runtime(runtime) : LiveProgramText.Length(program.StartAt, program.EndAt));
        if (program.IsLive && IsOnNow(now)) Add(LiveFactKind.Live, LiveStrings.Get("web.tv.detail.live", "Live"));
        // The library's genres, or the guide's categories where the library knows nothing. A guide's are not always tidy.
        var genres = Summary?.Genres.Count > 0 ? Summary.Genres : program.Categories;
        foreach (var genre in genres.Select(genre => (genre ?? "").Trim()).Where(genre => genre.Length > 0).Distinct(StringComparer.Ordinal).Take(3))
            // Not said twice: a category that is the kind's own name is the kind's chip.
            if (!string.Equals(genre, kindName, StringComparison.OrdinalIgnoreCase)) Add(LiveFactKind.Genre, genre);
        if (program.IsPremiere) Add(LiveFactKind.First, LiveStrings.Get("web.tv.detail.premiere", "Premiere"));
        else if (program.IsNew) Add(LiveFactKind.First, LiveStrings.Get("web.tv.onNow.new", "New"));
        Add(LiveFactKind.Stars, program.StarRating);
        return facts;
    }
}

public enum LiveFactKind { Kind, Rating, Length, Live, Genre, First, Stars }

public readonly record struct LiveFact(LiveFactKind Kind, string Text);

/// <summary>The one thing a title is marked with (WebUI <c>ProgramBadge</c>): a broadcast as it happens, while it is on; else a premiere or a first airing.</summary>
public enum LiveMark { None, Live, Premiere, New }

public static class LiveMarks
{
    public static LiveMark Of(TvProgram? program, bool onNow)
        => program == null ? LiveMark.None : onNow && program.IsLive ? LiveMark.Live : program.IsPremiere ? LiveMark.Premiere : program.IsNew ? LiveMark.New : LiveMark.None;

    public static string Text(LiveMark mark) => mark switch
    {
        LiveMark.Live => LiveStrings.Get("web.tv.detail.live", "Live"),
        LiveMark.Premiere => LiveStrings.Get("web.tv.detail.premiere", "Premiere"),
        LiveMark.New => LiveStrings.Get("web.tv.onNow.new", "New"),
        _ => "",
    };
}
