using SiloPlayer.Core.Models.Tv;

namespace SiloPlayer.Core.Services.Tv;

/// <summary>How the text of a guide cell is set.</summary>
public enum GuideCellLines
{
    /// <summary>No text: a channel of one-minute clips would be hundreds of cut titles.</summary>
    None,
    /// <summary>The title alone, small, on two lines (one in a compact row).</summary>
    Small,
    /// <summary>The title, and what fits of <see cref="GuideCellBody.Second"/> after it.</summary>
    One,
    /// <summary>The title over a second line.</summary>
    Two,
}

/// <summary>
/// What the inside of a cell shows at a width. <paramref name="Second"/> and <paramref name="Tail"/> are its second line. In
/// two lines: an episode is trimmed and the times after it (its tail) are kept whole; times are kept whole and the rating after
/// them (their tail) is left out where it does not fit. In one line they are an episode's number, shown whole or not at all, and
/// its name, shown when at least <see cref="GuideCellText.NameFloor"/> characters of it fit; neither ever shortens the title.
/// </summary>
/// <param name="Marked">The title carries its mark (<see cref="LiveMarks.Of"/>).</param>
/// <param name="Picture">The program's picture stands before the text.</param>
/// <param name="Stack">A block's mark stands before its count.</param>
public readonly record struct GuideCellBody(GuideCellLines Lines, string Title = "", string Second = "", string Tail = "", bool Marked = false, bool Picture = false, bool Stack = false);

/// <summary>
/// What one guide cell says (WebUI <c>components/tv/guideCell.ts</c>, <c>GuideCellBody.tsx</c>), worked out once for a cell. What
/// is shown of it depends on the width of the cell that is in view, past the channel column (<see cref="At"/>): that is made
/// of the same strings each time, so asking again while the guide scrolls makes nothing new.
/// </summary>
public sealed class GuideCellText
{
    // Narrower than this a cell shows no text; and below the second its title alone.
    private const double TextFrom = 44, TimeFrom = 108;
    // From here an episode's line has the times after it.
    private const double EpisodeTimesFrom = 260;
    private const double PictureFrom = 196, StackFrom = 170;
    // What the picture and the gap after it take of the width.
    private const double PictureTakes = 88;
    // Widths of the text alone, from which the title has its year, the times have their end, and a rating follows them.
    private const double YearFrom = 180, RangeFrom = 150, RatingFrom = 170;
    private const int NameCharacters = 8;

    private readonly string _bareTitle, _start, _end, _range, _rangeTail = "", _ratingTail = "", _blockLine = "";
    private readonly bool _hasPicture;

    public GuideCellText(GuideCell cell, LiveTimeText time)
    {
        Kind = cell.Kind;
        var (start, end) = Kind switch
        {
            GuideCellKind.Program => (cell.Cell.Program!.StartAt, cell.Cell.Program.EndAt),
            GuideCellKind.Block => (cell.Cell.Block!.StartAt, cell.Cell.Block.EndAt),
            _ => (DateTimeOffset.FromUnixTimeMilliseconds(cell.StartMs), DateTimeOffset.FromUnixTimeMilliseconds(cell.EndMs)),
        };
        (_start, _end) = time.Span(start, end);
        _range = LiveStrings.Get("web.tv.cell.timeRange", $"{_start} \u2013 {_end}", ("start", _start), ("end", _end));
        if (cell.Program is { } program)
        {
            _bareTitle = program.Title;
            // The movie's year, or the series' own.
            Title = LiveProgramText.WithYear(program.Title, cell.Summary?.Year);
            // Consecutive episodes of a series share its title; the episode's own number and name tell them apart.
            (EpisodeCode, EpisodeName) = LiveProgramText.Episode(program, null);
            Episode = LiveProgramText.EpisodeLine(program, null);
            _rangeTail = After(_range);
            if (!string.IsNullOrEmpty(program.Rating)) _ratingTail = LiveProgramText.Separator + program.Rating;
            _hasPicture = !string.IsNullOrEmpty(cell.Summary?.BackdropUrl) || !string.IsNullOrEmpty(cell.Summary?.PosterUrl) || !string.IsNullOrEmpty(program.ImageUrl);
            return;
        }
        Title = _bareTitle = Kind switch
        {
            GuideCellKind.Block => LiveProgramPanel.BlockHeading(cell.Cell.Block!.ProgramCount),
            GuideCellKind.Unlisted => LiveStrings.Get("tv.guide.noListings", "No listings"),
            _ => LiveStrings.Get("web.tv.cell.unavailable", "Nothing scheduled"),
        };
        if (Kind == GuideCellKind.Block) _blockLine = _range + LiveProgramText.Separator + LiveProgramText.Length(start, end);
    }

    public GuideCellKind Kind { get; }
    /// <summary>The title with its year, or what stands in for one.</summary>
    public string Title { get; }
    /// <summary>"S2:E6 · The Lighthouse"; empty for anything but an episode.</summary>
    public string Episode { get; } = "";
    public string EpisodeCode { get; } = "";
    public string EpisodeName { get; } = "";

    /// <summary>The cell read aloud, with the times of what it holds.</summary>
    public string Label(bool onNow)
    {
        if (Kind == GuideCellKind.Unavailable)
            return LiveStrings.Get("web.tv.cell.unavailableLabel", $"Nothing scheduled, {_start} to {_end}", ("start", _start), ("end", _end));
        var title = Episode.Length > 0 ? Title + LiveProgramText.Separator + Episode : Title;
        return onNow && Kind != GuideCellKind.Unlisted
            ? LiveStrings.Get("web.tv.cell.labelNow", $"{title}, on now, {_start} to {_end}", ("title", title), ("start", _start), ("end", _end))
            : LiveStrings.Get("web.tv.cell.label", $"{title}, {_start} to {_end}", ("title", title), ("start", _start), ("end", _end));
    }

    /// <summary>What the cell shows where <paramref name="width"/> pixels of it are in view.</summary>
    /// <param name="selected">Only the selected cell shows a picture, and only where there is room beside its text.</param>
    public GuideCellBody At(double width, bool compact, bool selected = false)
    {
        // Not the default of the struct: that has no texts at all.
        if (width < TextFrom) return new(GuideCellLines.None);
        if (Kind is GuideCellKind.Unavailable or GuideCellKind.Unlisted) return new(GuideCellLines.One, Title);
        if (Kind == GuideCellKind.Block)
            return compact ? new(GuideCellLines.One, Title, Stack: width >= StackFrom) : new(GuideCellLines.Two, Title, _blockLine, Stack: width >= StackFrom);
        if (width < TimeFrom) return new(GuideCellLines.Small, _bareTitle);

        var picture = selected && !compact && _hasPicture && width >= PictureFrom;
        var text = picture ? width - PictureTakes : width;
        // The panel and the label keep the year where the title needs the whole cell.
        var title = text < YearFrom ? _bareTitle : Title;
        if (compact) return new(GuideCellLines.One, title, EpisodeCode, EpisodeName, Marked: true);
        return Episode.Length > 0
            ? new(GuideCellLines.Two, title, Episode, width >= EpisodeTimesFrom ? _rangeTail : "", Marked: true, Picture: picture)
            : new(GuideCellLines.Two, title, text < RangeFrom ? _start : _range, text >= RatingFrom ? _ratingTail : "", Marked: true, Picture: picture);
    }

    /// <summary>
    /// Whether the label is worth a tooltip at a width: any program or block whose text may be cut short. The text is not
    /// measured. A compact row shows no times at all, so there the label, which has them, is offered at every width.
    /// </summary>
    public bool IsCutAt(double width, bool compact)
        => width < TextFrom || Kind is GuideCellKind.Program or GuideCellKind.Block && (compact || width < EpisodeTimesFrom);

    /// <summary>
    /// Times that stand after an episode's name, with the dot between them. Times with Arabic or Hebrew letters are read from the
    /// right, and what is written last of them stands at their left, where the name is.
    /// </summary>
    public static string After(string times)
        => times.Any(static letter => letter is >= '\u0590' and <= '\u08FF' && char.IsLetter(letter)) ? times + " \u00B7\u00A0" : LiveProgramText.Separator + times;

    /// <summary>How many characters of an episode's name must fit for a one-line cell to show it: "· Re…" after the number tells nothing.</summary>
    public static int NameFloor(string name) => Math.Min(NameCharacters, name.EnumerateRunes().Count());
}
