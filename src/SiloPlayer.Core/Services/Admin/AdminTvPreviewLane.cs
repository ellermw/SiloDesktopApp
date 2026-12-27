using SiloPlayer.Core.Models.Admin;
using SiloPlayer.Core.Models.Tv;
using SiloPlayer.Core.Services.Tv;

namespace SiloPlayer.Core.Services.Admin;

/// <summary>A mark of the ruler over the preview's row.</summary>
/// <param name="IsDay">Midnight, said as the day it starts.</param>
/// <param name="IsCovered">The mark of now stands where its text would: only the line is drawn.</param>
public sealed record AdminTvPreviewHour(double Left, string Text, bool IsDay, bool IsCovered);

/// <summary>Where a cell of the row stands, in pixels from its start. A program that began before now is cut there.</summary>
/// <param name="Key">The same entry has it in the next answer too.</param>
public sealed record AdminTvPreviewCell(string Key, double Left, double Width, bool IsBlock);

/// <summary>What a cell says inside, by how wide it is. Nothing where it is too narrow to be read.</summary>
/// <param name="IsSmall">Only the title fits, in small text on up to two lines.</param>
/// <param name="Second">The line under the title, cut short where it does not fit.</param>
/// <param name="SecondEnd">What follows it and is never cut.</param>
/// <param name="HasMark">The mark of a run of short programs stands before the text.</param>
public sealed record AdminTvPreviewLines(string Title, string? Second = null, string? SecondEnd = null, bool IsSmall = false, bool HasMark = false);

/// <summary>What the preview says of one entry of the row.</summary>
/// <param name="Heading">Its title, with the year of a movie and the episode of a show, for the line under the row.</param>
/// <param name="Facts">When, how long and how it is rated, after the heading.</param>
/// <param name="Label">The cell read aloud.</param>
public sealed record AdminTvPreviewText(string Heading, string Facts, string Label);

/// <summary>
/// The next 24 hours of a draft rule as one guide row (WebUI <c>channelPreview.ts</c>, <c>GuideLane</c>, <c>guideCell.ts</c>): a ruler of the viewer's
/// own hours and a cell per entry. A row can hold 1,500 entries: where they stand is worked out once, and what one says when it is drawn.
/// </summary>
public sealed class AdminTvPreviewLane
{
    /// <summary>The scale: an hour is this wide.</summary>
    public const double HourWidth = 200;
    public const double RulerHeight = 28, Height = 60;
    /// <summary>The room the mark of now takes at the start of the ruler.</summary>
    public const double NowWidth = 100;
    // Cells narrower than these show no text, no time, and no time beside an episode.
    private const double MinText = 44, MinTime = 108, MinEpisodeAndTime = 260, MinMark = 170, MinYear = 180, MinTimeRange = 150, MinRating = 170;
    private static readonly TimeSpan Quarter = TimeSpan.FromMinutes(15);

    private readonly IReadOnlyList<AdminTvPreviewSlot> _slots;
    private readonly LiveTimeText _times;
    private readonly Dictionary<string, int> _byKey = new(StringComparer.Ordinal);

    public AdminTvPreviewLane(AdminTvSchedulePreview preview, LiveTimeText times)
    {
        (_slots, _times) = (preview.Slots, times);
        var (from, to) = (preview.From, preview.To);
        Width = Math.Max(1, X(to));
        var cells = new AdminTvPreviewCell[_slots.Count];
        for (var at = 0; at < cells.Length; at++)
        {
            var slot = _slots[at];
            var isBlock = slot.Kind == AdminTvPreviewSlot.Block;
            var left = X(slot.StartAt < from ? from : slot.StartAt);
            var right = X(slot.EndAt > to ? to : slot.EndAt);
            // A title can air twice in a day: its start tells the two apart.
            var key = (isBlock ? "block" : slot.MediaItemId ?? "slot") + "@" + slot.StartAt.UtcTicks;
            cells[at] = new(key, left, Math.Max(2, right - left), isBlock);
            _byKey.TryAdd(key, at);
        }
        Cells = cells;
        Now = LiveStrings.Get("web.tv.guide.nowLine", "Now " + times.Time(from), ("time", times.Time(from)));
        Hours = HoursOf(from, to);

        double X(DateTimeOffset at) => (at - from).TotalHours * HourWidth;
    }

    public double Width { get; }
    public IReadOnlyList<AdminTvPreviewCell> Cells { get; }
    public IReadOnlyList<AdminTvPreviewHour> Hours { get; }
    /// <summary>"Now 9:41 PM": the row starts at now, and its first cell is what is on.</summary>
    public string Now { get; }

    /// <summary>The hours of the viewer's own clock: a zone half an hour off has its hours on UTC's half hours.</summary>
    private IReadOnlyList<AdminTvPreviewHour> HoursOf(DateTimeOffset from, DateTimeOffset to)
    {
        var midnights = TvTimeZones.MidnightsWithin(from, to, _times.Zone).Select(at => at.UtcTicks).ToHashSet();
        var hours = new List<AdminTvPreviewHour>();
        for (var at = NextHour(from); at < to; at = NextHour(at))
        {
            var left = (at - from).TotalHours * HourWidth;
            var isDay = midnights.Contains(at.UtcTicks);
            hours.Add(new(left, isDay ? _times.Day(at, brief: true) : _times.Time(at), isDay, left < NowWidth));
        }
        return hours;
    }

    // Zone offsets are whole quarter hours, so the start of an hour is found on one.
    private DateTimeOffset NextHour(DateTimeOffset after)
    {
        var at = new DateTimeOffset((after.UtcTicks / Quarter.Ticks + 1) * Quarter.Ticks, TimeSpan.Zero);
        for (var step = 0; step < 8 && TimeZoneInfo.ConvertTime(at, _times.Zone).Minute != 0; step++) at += Quarter;
        return at;
    }

    /// <summary>The cells that stand between two places of the row: from <c>First</c> up to and without <c>End</c>.</summary>
    public (int First, int End) Within(double left, double right)
    {
        // The entries follow one another, so both ends are found by halving.
        var first = Find(cell => cell.Left + cell.Width > left);
        return (first, Math.Max(first, Find(cell => cell.Left >= right)));

        int Find(Func<AdminTvPreviewCell, bool> reached)
        {
            var (low, high) = (0, Cells.Count);
            while (low < high)
            {
                var middle = (low + high) / 2;
                if (reached(Cells[middle])) high = middle; else low = middle + 1;
            }
            return low;
        }
    }

    /// <summary>Where the entry stands in this row, or -1. The one picked stays picked in the next answer while it is still in it.</summary>
    public int IndexOf(string? key) => key != null && _byKey.TryGetValue(key, out var at) ? at : -1;

    /// <summary>What a cell is colored by: the type set for the whole channel, or its own; null for none.</summary>
    /// <param name="channelKind">The type set on the channel, <c>none</c> for no type, or empty for each program's own.</param>
    public string? KindOf(int index, string channelKind) => LiveProgramText.KnownKind(channelKind.Length > 0 ? channelKind : OwnKind(_slots[index]));

    // The types the library gives its titles, as the guide colors them.
    private static string? OwnKind(AdminTvPreviewSlot slot) => slot.Kind == AdminTvPreviewSlot.Block || string.IsNullOrEmpty(slot.MediaType) ? null
        : slot.MediaType == "movie" ? "movie" : "series";

    /// <summary>What a cell says inside at its width, as the viewer's guide draws it; null for one too narrow for text.</summary>
    public AdminTvPreviewLines? LinesOf(int index)
    {
        var (slot, width) = (_slots[index], Cells[index].Width);
        if (width < MinText) return null;
        if (slot.Kind == AdminTvPreviewSlot.Block)
            return new(BlockTitle(slot), Range(slot) + LiveProgramText.Separator + Length(slot), HasMark: width >= MinMark);
        var title = slot.Title ?? "";
        if (width < MinTime) return new(title, IsSmall: true);
        // The line under the row and the label keep the year when the title needs the whole cell.
        if (width >= MinYear) title = WithYear(slot);
        if (Episode(slot) is { Length: > 0 } episode) return new(title, episode, width >= MinEpisodeAndTime ? LiveProgramText.Separator + Range(slot) : null);
        var time = width < MinTimeRange ? _times.Span(slot.StartAt, slot.EndAt).Start : Range(slot);
        return new(title, width >= MinRating && !string.IsNullOrEmpty(slot.ContentRating) ? time + LiveProgramText.Separator + slot.ContentRating : time);
    }

    public AdminTvPreviewText TextOf(int index)
    {
        var slot = _slots[index];
        var heading = slot.Kind == AdminTvPreviewSlot.Block ? BlockTitle(slot)
            : Episode(slot) is { Length: > 0 } episode ? WithYear(slot) + LiveProgramText.Separator + episode : WithYear(slot);
        var facts = Range(slot) + LiveProgramText.Separator + Length(slot);
        if (!string.IsNullOrEmpty(slot.ContentRating)) facts += LiveProgramText.Separator + slot.ContentRating;
        var (start, end) = _times.Span(slot.StartAt, slot.EndAt);
        return new(heading, facts, index == 0
            ? LiveStrings.Get("web.tv.cell.labelNow", $"{heading}, on now, {start} to {end}", ("title", heading), ("start", start), ("end", end))
            : LiveStrings.Get("web.tv.cell.label", $"{heading}, {start} to {end}", ("title", heading), ("start", start), ("end", end)));
    }

    private static string BlockTitle(AdminTvPreviewSlot slot) =>
        LiveStrings.Get("web.tv.block.count", slot.ProgramCount == 1 ? "1 short program" : LiveStrings.Count(slot.ProgramCount) + " short programs", ("count", slot.ProgramCount));

    private static string Length(AdminTvPreviewSlot slot) => LiveProgramText.Length(slot.StartAt, slot.EndAt);

    // A show's own year says nothing of the episode.
    private static string WithYear(AdminTvPreviewSlot slot) => LiveProgramText.WithYear(slot.Title ?? "", slot.MediaType == "movie" ? slot.Year : null);

    private static string Episode(AdminTvPreviewSlot slot) =>
        LiveProgramText.EpisodeLine(new TvProgram { Subtitle = slot.Subtitle, SeasonNumber = slot.SeasonNumber, EpisodeNumber = slot.EpisodeNumber }, null);

    private string Range(AdminTvPreviewSlot slot)
    {
        var (start, end) = _times.Span(slot.StartAt, slot.EndAt);
        return LiveStrings.Get("web.tv.cell.timeRange", $"{start} \u2013 {end}", ("start", start), ("end", end));
    }
}
